// SPDX-License-Identifier: MIT
// Client-side game-look talk window for non-NPC creatures (1.0, kiln#426):
// Because Enshrouded's HUD 26 (NpcDialog) requires an NpcDialogRecord in G38UiPlayData, Kiln opens its own
// UiStyle.Player UiScreen when a player interacts with a creature that has Npcs.Topics or Npcs.MenuLine.
// Supports localized MenuLine, MenuSay replies, Topics (with NpcTopicHint, Reply, Close, OnPick), Farewells,
// and vendor/crafting topics (NpcTopic.OpenScreen -> Ui.OpenEntityScreen).
namespace Kiln;

internal sealed record CreatureTalkTopic(
    uint WireId,
    UiText Label,
    UiText? Reply,
    NpcTopicHint Hint,
    bool Close,
    EntityScreenKind? OpenScreen,
    EntityId OpenScreenTarget);

internal sealed record CreatureTalkSession(
    uint Entity,
    string SpeakerName,
    UiText? MenuLine,
    UiText? Farewell,
    CreatureTalkTopic[] Topics,
    bool IsRemote);

internal static class CreatureTalkWindow
{
    private static readonly UiText LeaveLabel = UiText.Of(
        ("en", "Leave"),
        ("de", "Verlassen"),
        ("fr", "Quitter"),
        ("es", "Salir"),
        ("pt", "Sair"),
        ("it", "Esci"),
        ("pl", "Odejdź"),
        ("ru", "Уйти"),
        ("ja", "立ち去る"),
        ("ko", "떠나기"),
        ("zh", "离开"),
        ("zh-tw", "離開"),
        ("uk", "Піти"),
        ("tr", "Ayrıl"),
        ("th", "ออก"));

    internal static string LeaveLabelFor(string language) => LeaveLabel.For(language);

    private const uint CloseReplyBubbleMs = 5000;
    private const uint FarewellBubbleMs = 4000;
    private const long PendingReplyLifetimeMs = 5000;
    private const int MaxPendingReplies = 16;

    private static readonly object Gate = new();
    private static ActiveTalk? _active;
    private static readonly Dictionary<uint, (UiText Text, long UntilMs)> PendingReplies = new();

    // Test seams (null in production).
    internal static Action<CreatureTalkSession>? OpenHook;
    internal static Action<EntityId, EntityScreenKind>? OpenScreenHook;
    internal static Action<uint, UiText, uint>? ShowBubbleHook;
    internal static Func<string>? LanguageHook;

    internal sealed class ActiveTalk
    {
        public required CreatureTalkSession Session;
        public UiScreen? Screen;
        public UiText? CurrentSpeech;
        public bool OpenedScreen;
        public bool ClosedByCloseTopic;
    }

    internal static ActiveTalk? Active
    {
        get { lock (Gate) return _active; }
    }

    internal static void Open(CreatureTalkSession session)
    {
        UiText? initialSpeech = session.MenuLine;
        lock (Gate)
        {
            var now = NpcSpeechEngine.Clock();
            if (PendingReplies.TryGetValue(session.Entity, out var pending) && pending.UntilMs >= now)
            {
                initialSpeech = pending.Text;
                PendingReplies.Remove(session.Entity);
            }
        }
        var adjusted = session with { MenuLine = initialSpeech };
        if (OpenHook is { } hook)
        {
            lock (Gate) _active = new ActiveTalk { Session = adjusted, CurrentSpeech = initialSpeech };
            hook(adjusted);
            return;
        }
        CloseCurrent(showFarewell: false);
        var state = new ActiveTalk { Session = adjusted, CurrentSpeech = initialSpeech };
        UiScreen? screen = null;
        try
        {
            screen = Ui.Screen(new UiText(adjusted.SpeakerName), ui => Draw(ui, state), new UiScreenOptions
            {
                Style = UiStyle.Player,
                Width = 640,
                Height = 440,
                CloseOnEscape = true,
                DimBackground = false,
                TitleBar = true,
                CloseButton = true,
            });
            state.Screen = screen;
            screen.Closed += () => OnScreenClosed(state);
            lock (Gate) _active = state;
            screen.Open();
        }
        catch (Exception ex)
        {
            ModLog.Warn($"kiln.npcspeech: could not open creature talk window for entity {adjusted.Entity}: {ex.Message}");
            screen?.Dispose();
            lock (Gate) if (ReferenceEquals(_active, state)) _active = null;
        }
    }

    internal static bool TryShowReply(uint entity, UiText text)
    {
        lock (Gate)
        {
            if (_active is { } a && a.Session.Entity == entity)
            {
                a.CurrentSpeech = text;
                return true;
            }
            // On a host, do not buffer replies for real friendly NPCs (which use HUD 26, not CreatureTalkWindow).
            if (NpcSpeechEngine.IsHost && !NpcSpeechEngine.IsKnownCreature(entity)) return false;
            var now = NpcSpeechEngine.Clock();
            if (PendingReplies.Count > 0)
            {
                List<uint>? expired = null;
                foreach (var (k, v) in PendingReplies)
                    if (v.UntilMs < now) (expired ??= []).Add(k);
                if (expired is not null)
                    foreach (var k in expired) PendingReplies.Remove(k);
            }
            if (PendingReplies.Count >= MaxPendingReplies && !PendingReplies.ContainsKey(entity))
            {
                uint oldestKey = 0;
                var oldestUntil = long.MaxValue;
                foreach (var (k, v) in PendingReplies)
                    if (v.UntilMs < oldestUntil) { oldestUntil = v.UntilMs; oldestKey = k; }
                if (oldestKey != 0) PendingReplies.Remove(oldestKey);
            }
            PendingReplies[entity] = (text, now + PendingReplyLifetimeMs);
            return false;
        }
    }

    internal static void CloseIfEntity(uint entity)
    {
        ActiveTalk? current;
        lock (Gate)
        {
            PendingReplies.Remove(entity);
            current = _active;
            if (current is null || current.Session.Entity != entity) return;
        }
        CloseCurrent(showFarewell: false);
    }

    internal static void CloseAll()
    {
        lock (Gate) PendingReplies.Clear();
        CloseCurrent(showFarewell: false);
    }

    private static void CloseCurrent(bool showFarewell)
    {
        ActiveTalk? old;
        lock (Gate)
        {
            old = _active;
            _active = null;
        }
        if (old is null) return;
        if (!showFarewell) old.OpenedScreen = true;  // suppress farewell bubble on forced close
        try
        {
            old.Screen?.Close();
            old.Screen?.Dispose();
        }
        catch (Exception) { }
    }

    private static string CurrentLanguage()
    {
        if (LanguageHook is { } hook) return hook();
        try { return GameLanguage.Current; }
        catch (Exception) { return "en-us"; }
    }

    private static string FormatTopicLabel(CreatureTalkTopic topic, string lang)
    {
        var label = topic.Label.For(lang);
        return topic.Hint switch
        {
            NpcTopicHint.MainQuest => $"[!] {label}",
            NpcTopicHint.Attention => $"[?] {label}",
            NpcTopicHint.Hint => $"[*] {label}",
            _ => label,
        };
    }

    private static void Draw(UiDraw ui, ActiveTalk state)
    {
        // Auto-close if player left play state (main menu / loading).
        try
        {
            if (Ui.Screens.Available && Ui.Screens.Current is { State: not GameUiState.None and not GameUiState.Play })
            {
                state.OpenedScreen = true;
                ui.CloseScreen();
                return;
            }
        }
        catch (Exception) { }

        var lang = CurrentLanguage();
        UiText? speech;
        lock (Gate) speech = state.CurrentSpeech;

        if (speech is not null)
        {
            ui.TextWrapped(speech.For(lang));
            ui.Separator();
        }

        foreach (var topic in state.Session.Topics)
        {
            using var _ = ui.Id($"topic_{topic.WireId:x8}");
            if (ui.Button(FormatTopicLabel(topic, lang), -1, 0))
            {
                HandlePick(state, topic, closeScreen: () => ui.CloseScreen());
                return;
            }
        }

        ui.Separator();
        if (ui.Button(LeaveLabel.For(lang), 140, 0))
            ui.CloseScreen();
    }

    internal static bool SimulatePickForTests(uint wireId)
    {
        ActiveTalk? state;
        lock (Gate) state = _active;
        if (state is null) return false;
        var topic = state.Session.Topics.FirstOrDefault(t => t.WireId == wireId);
        if (topic is null) return false;
        HandlePick(state, topic, () => OnScreenClosed(state));
        return true;
    }

    internal static void SimulateLeaveForTests()
    {
        ActiveTalk? state;
        lock (Gate) state = _active;
        if (state is not null) OnScreenClosed(state);
    }

    private static void HandlePick(ActiveTalk state, CreatureTalkTopic topic, Action closeScreen)
    {
        if (topic.OpenScreen is { } screenKind)
        {
            state.OpenedScreen = true;
            closeScreen();
            NpcSpeechEngine.OnCreatureTopicPicked(state.Session.Entity, topic.WireId, state.Session.IsRemote);
            var target = topic.OpenScreenTarget.IsNone ? new EntityId(state.Session.Entity) : topic.OpenScreenTarget;
            OpenEntityScreen(target, screenKind);
            return;
        }
        if (topic.Close)
        {
            state.ClosedByCloseTopic = true;
            closeScreen();
            if (topic.Reply is { } reply) ShowCreatureBubble(state.Session.Entity, reply, CloseReplyBubbleMs);
            NpcSpeechEngine.OnCreatureTopicPicked(state.Session.Entity, topic.WireId, state.Session.IsRemote);
            return;
        }
        if (topic.Reply is { } inlineReply)
        {
            lock (Gate) state.CurrentSpeech = inlineReply;
        }
        NpcSpeechEngine.OnCreatureTopicPicked(state.Session.Entity, topic.WireId, state.Session.IsRemote);
    }

    private static void OnScreenClosed(ActiveTalk state)
    {
        lock (Gate)
        {
            if (ReferenceEquals(_active, state)) _active = null;
        }
        if (!state.OpenedScreen && !state.ClosedByCloseTopic)
        {
            if (!state.Session.IsRemote) NpcSpeechEngine.OnLocalCreatureTalkClosed(state.Session.Entity);
            if (state.Session.Farewell is { } farewell)
                ShowCreatureBubble(state.Session.Entity, farewell, FarewellBubbleMs);
        }
        try { state.Screen?.Dispose(); }
        catch (Exception) { }
    }

    private static void OpenEntityScreen(EntityId target, EntityScreenKind kind)
    {
        if (OpenScreenHook is { } hook)
        {
            hook(target, kind);
            return;
        }
        if (!Ui.CanOpenEntityScreen(kind)) return;
        try
        {
            _ = Ui.OpenEntityScreen(target, kind).ContinueWith(
                static t => { _ = t.Exception; },
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }
        catch (Exception) { }
    }

    private static void ShowCreatureBubble(uint entity, UiText text, uint ms)
    {
        if (ShowBubbleHook is { } hook)
        {
            hook(entity, text, ms);
            return;
        }
        var json = SpeechText.Json(text);
        var tag = SpeechText.Tag(json);
        if (SpeechNative.Text(tag, json) == SpeechNative.Ok)
            SpeechNative.Say(entity, tag, ms);
    }

    internal static void ResetForTests()
    {
        CloseAll();
        OpenHook = null;
        OpenScreenHook = null;
        ShowBubbleHook = null;
        LanguageHook = null;
    }
}
