// SPDX-License-Identifier: MIT
// What the player of this client is doing (kiln.ui.activity, since 1.0): one answer from the game's screens, its text
// fields, the player's health and its "ready for gameplay" mark (native/services/ui/activity.cpp).
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>What the player at this computer is doing (<see cref="ClientActivity.Kind"/>). Since 1.0.</summary>
public enum ClientActivityKind
{
    /// <summary>Kiln cannot tell: a dedicated server, the moment after the first read in a world, or a game build Kiln has
    /// not measured. Never take it for "not playing".</summary>
    Unknown = 0,

    /// <summary>The main menu, the screen before it, or the credits, also while the player types there.</summary>
    MainMenu = 1,

    /// <summary>A loading screen, the story film before or after it, or the world round the player is still loading.</summary>
    Loading = 2,

    /// <summary>In the world with the game's HUD: the keys move the character. On a game build where the capability
    /// <c>ui.activity_game</c> is off, Kiln cannot see the game's own text fields: this is then also the answer while the
    /// player types in the game's chat.</summary>
    Playing = 3,

    /// <summary>In the world, and a text field has the keyboard (the game's or Kiln's): the keys write text.</summary>
    Typing = 4,

    /// <summary>A window is open: the inventory, a chest, a settings page, the pause menu, or one of Kiln's.</summary>
    Menu = 5,

    /// <summary>The world map is on screen.</summary>
    Map = 6,

    /// <summary>The character is dead and not back yet.</summary>
    Dead = 7,
}

/// <summary>One answer to "what is the player doing" (<see cref="Client.Activity"/>). Since 1.0.</summary>
/// <param name="Kind">What the player is doing; <see cref="ClientActivityKind.Unknown"/> when Kiln cannot tell.</param>
/// <param name="AreaLoaded">The game has finished loading the world round the player; null when Kiln cannot tell (no
/// world, or a game build where the game's mark is not measured).</param>
public readonly record struct ClientActivity(ClientActivityKind Kind, bool? AreaLoaded)
{
    /// <summary>What to show: "Playing", "In a menu" and so on; "Unknown" when Kiln cannot tell.</summary>
    public string DisplayName => Kind switch
    {
        ClientActivityKind.MainMenu => "Main menu",
        ClientActivityKind.Loading => "Loading",
        ClientActivityKind.Playing => "Playing",
        ClientActivityKind.Typing => "Typing",
        ClientActivityKind.Menu => "In a menu",
        ClientActivityKind.Map => "On the map",
        ClientActivityKind.Dead => "Dead",
        _ => "Unknown",
    };
}

public static unsafe partial class Client
{
    // kiln_ui_activity.h's KilnUiActivity and KilnUiActivityApi
    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeActivity
    {
        public uint Size;
        public byte Kind, AreaLoaded, Reserved0, Reserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ActivityTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<NativeActivity*, int> Read;
    }

    private static ActivityTable* _activity;

    /// <summary>What the player at this computer is doing: playing, typing, in a menu, on the map, dead, loading or in the
    /// main menu, and whether the world round them has loaded. One answer, so a mod that only acts on a key while the
    /// player plays asks <c>Kind == ClientActivityKind.Playing</c> and nothing else. It is the game client's own view and
    /// needs no mod on the server.</summary>
    /// <remarks>
    /// <para><see cref="ClientActivityKind.Unknown"/> is not "no": a dedicated server, a Kiln before 1.0, a game build
    /// Kiln has not measured, and the first moment in a world answer it. Kiln starts looking the first time a mod reads
    /// this, and what it looks at is as of the client world's last step.</para>
    /// <para>Any thread. Since 1.0.</para>
    /// </remarks>
    /// <example><code>
    /// var now = Client.Activity;
    /// if (now.Kind == ClientActivityKind.Playing)
    ///     OpenMyPanel();
    /// </code></example>
    [AnyThread]
    public static ClientActivity Activity
    {
        get
        {
            var t = _activity != null ? _activity : (_activity = Services.Get<ActivityTable>("kiln.ui.activity", 1));
            if (t == null || t->Read == null) return default;
            var native = new NativeActivity { Size = (uint)sizeof(NativeActivity) };
            if (t->Read(&native) != 0) return default;
            var kind = native.Kind <= (byte)ClientActivityKind.Dead ? (ClientActivityKind)native.Kind : ClientActivityKind.Unknown;
            return new ClientActivity(kind, native.AreaLoaded switch { 1 => false, 2 => true, _ => null });
        }
    }
}
