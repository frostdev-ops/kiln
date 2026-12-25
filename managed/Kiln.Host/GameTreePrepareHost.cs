// SPDX-License-Identifier: MIT
// Pre-world game-tree prepare driver in Kiln.Host (1.0, kiln#389): registers a native callback on kiln.skills
// (set_prepare_callback) during HostRuntime.Start so that right after kiln.skills reads the base SkillTreeResource
// (as ShroudForge, EML, or other loaders left it) and before the first world's tree is built (or a joining client's
// GameTreeGate HELLO builds its preview), every enabled mod overriding Mod.OnGameTree(GameTreeContext) runs in
// deterministic mod-id order on both dedicated servers and clients.
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Kiln.Host;

internal static unsafe class GameTreePrepareHost
{
    private const string ServiceName = "kiln.skills";
    private const uint ServiceVersion = 1;
    // Offsets in KilnSkillsApi (kiln_skills.h):
    // header (8) + status (8) + define (8) = 24 for undefine_owner;
    // header (8) + 31 pointers through bridge_state (248) + base_tree (8) = 264 for set_prepare_callback (size 272).
    private const uint OffsetUndefineOwner = 24;
    private const uint OffsetSetPrepareCallback = 264;
    private const uint RequiredTableSize = 272;

    private static ModManager? _mods;
    private static Action<LogLevel, string>? _log;
    private static delegate* unmanaged[Cdecl]<ulong, uint> _undefineOwner;
    private static int _ran;

    internal static void Register(Func<string, uint, nint> service, ulong hostOwner, ModManager mods, Action<LogLevel, string> log)
    {
        try
        {
            var ptr = service(ServiceName, ServiceVersion);
            if (ptr == 0) return;
            var size = *(uint*)ptr;
            if (size < RequiredTableSize) return;
            var setCb = *(delegate* unmanaged[Cdecl]<ulong, delegate* unmanaged[Cdecl]<void*, void>, void*, int>*)(ptr + OffsetSetPrepareCallback);
            if (setCb == null) return;
            _undefineOwner = *(delegate* unmanaged[Cdecl]<ulong, uint>*)(ptr + OffsetUndefineOwner);
            _mods = mods;
            _log = log;
            Volatile.Write(ref _ran, 0);
            var rc = setCb(hostOwner, &OnNativePrepare, null);
            if (rc != KilnAbi.Ok)
                log(LogLevel.Warn, $"skills: set_prepare_callback returned rc {rc}; Mod.OnGameTree will not run");
        }
        catch (Exception e)
        {
            log(LogLevel.Warn, $"skills: pre-world game-tree hook not registered: {e.Message}");
        }
    }

    internal static void ResetForTests()
    {
        _mods = null;
        _log = null;
        _undefineOwner = null;
        Volatile.Write(ref _ran, 0);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativePrepare(void* user)
    {
        try
        {
            if (Interlocked.Exchange(ref _ran, 1) != 0) return;
            if (_mods is not { } mods || _log is not { } log) return;
            RunAll(mods, log);
        }
        catch (Exception e)
        {
            try { _log?.Invoke(LogLevel.Error, $"skills: pre-world game-tree prepare failed: {e}"); }
            catch { }
        }
    }

    internal static void RunAll(ModManager mods, Action<LogLevel, string> log)
    {
        var candidates = mods.RegistryCandidates()
            .OrderBy(c => c.Manifest.Id, StringComparer.Ordinal)
            .ToList();
        var invoked = 0;
        foreach (var (manifest, directory) in candidates)
        {
            if (!manifest.HasCode || manifest.Libraries is not null) continue;
            var src = mods.GameTreeAuthorSource(manifest, directory);
            var entryDll = Path.Combine(src.InstalledDirectory, manifest.EntryAssembly);
            if (!MightOverrideOnGameTree(entryDll, manifest.EntryAssembly, src.Package)) continue;
            RunOne(mods, manifest, directory, src, log, ref invoked);
        }
        if (invoked > 0)
            log(LogLevel.Info, $"skills: ran Mod.OnGameTree for {invoked} mod(s) before first tree build");
    }

    private static void UndefinePartialEdits(ModManager mods, ulong owner)
    {
        try
        {
            var fn = _undefineOwner;
            if (fn == null)
            {
                var ptr = mods.Host.Service(ServiceName, ServiceVersion);
                if (ptr != 0 && *(uint*)ptr >= OffsetUndefineOwner + (uint)sizeof(nint))
                    fn = *(delegate* unmanaged[Cdecl]<ulong, uint>*)(ptr + OffsetUndefineOwner);
            }
            if (fn != null) fn(owner);
        }
        catch { }
    }

    private static void RunOne(
        ModManager mods,
        Manifest manifest,
        string directory,
        (string InstalledDirectory, ModPackage? Package, ModFiles? Files, string DataDirectory, ModInfo Info) src,
        Action<LogLevel, string> log,
        ref int invoked)
    {
        ModLoadContext? alc = null;
        ulong persistentOwner = 0;
        GameTreeContext? gctx = null;
        ModContext? modCtx = null;
        ulong startMark = 0;
        try
        {
            // the crash guard: a mod whose last start never returned gets no OnGameTree either
            if (!mods.BeginStart(manifest, src.InstalledDirectory, src.Package, out startMark))
            {
                log(LogLevel.Warn, $"skills: {manifest.Id}.OnGameTree did not run: the mod is {NativeStartGuard.Reason}");
                return;
            }
            alc = new ModLoadContext(manifest.Id + ":gametree", src.InstalledDirectory, package: src.Package);
            var entryPath = Path.Combine(src.InstalledDirectory, manifest.EntryAssembly);
            var asm = alc.LoadFile(entryPath);
            var type = string.IsNullOrEmpty(manifest.EntryType)
                ? asm.GetTypes().FirstOrDefault(t => !t.IsAbstract && typeof(Mod).IsAssignableFrom(t))
                : asm.GetType(manifest.EntryType);
            if (type is null) return;
            var method = type.GetMethod(nameof(Mod.OnGameTree), BindingFlags.Instance | BindingFlags.Public, [typeof(GameTreeContext)]);
            if (method is null || method.DeclaringType == typeof(Mod)) return;

            var instance = (Mod)Activator.CreateInstance(type)!;
            // Persistent owner so edits/labels submitted in OnGameTree remain active for the process.
            persistentOwner = mods.Host.OwnerCreate("gametree:" + manifest.Id);
            modCtx = HostAccess.CreateContext(src.Info, persistentOwner, src.DataDirectory);
            if (src.Files is not null) modCtx.Files = src.Files;
            modCtx.GateGeneration = GateGeneration.Of(manifest);
            modCtx.BuiltForApi = ModApiBuiltFor.Of(manifest);
            HostAccess.Bind(instance, modCtx);
            gctx = new GameTreeContext(manifest.Id, mods.Side, persistentOwner, directory);
            var prevMod = ModContext.CurrentMod;
            ModContext.CurrentMod = modCtx;
            var prevFlow = ModAttribution.Enter(modCtx);
            try
            {
                instance.OnGameTree(gctx);
                invoked++;
            }
            finally
            {
                gctx.Close();
                ModContext.CurrentMod = prevMod;
                ModAttribution.Restore(prevFlow);
                modCtx.EndBoot();
            }
        }
        catch (Exception e)
        {
            log(LogLevel.Error, $"skills: {manifest.Id}.OnGameTree failed: {e}");
            if (persistentOwner != 0)
            {
                // Roll back any partial edits/labels submitted before the throw: OwnerRevoke alone does not undefine
                // definitions already stored by kiln.skills.
                UndefinePartialEdits(mods, persistentOwner);
                try { mods.Host.OwnerRevoke(persistentOwner); }
                catch { }
            }
        }
        finally
        {
            mods.EndStart(startMark);
            try { alc?.Unload(); }
            catch { }
        }
    }

    /// <summary>Fast PE metadata check: true only if the assembly references <see cref="GameTreeContext"/>.</summary>
    internal static bool MightOverrideOnGameTree(string assemblyPath, string? relativePath = null, ModPackage? package = null)
    {
        try
        {
            Stream stream;
            if (package is not null)
            {
                var rel = (relativePath ?? Path.GetFileName(assemblyPath)).Replace('\\', '/');
                if (!package.Exists(rel)) return false;
                stream = new MemoryStream(package.ReadBytes(rel));
            }
            else
            {
                if (!File.Exists(assemblyPath)) return false;
                stream = File.OpenRead(assemblyPath);
            }
            using (stream)
            using (var pe = new PEReader(stream))
            {
                if (!pe.HasMetadata) return false;
                var md = pe.GetMetadataReader();
                foreach (var handle in md.TypeReferences)
                {
                    var tr = md.GetTypeReference(handle);
                    if (md.StringComparer.Equals(tr.Name, nameof(GameTreeContext)) &&
                        md.StringComparer.Equals(tr.Namespace, "Kiln"))
                        return true;
                }
                return false;
            }
        }
        catch (Exception)
        {
            return false;
        }
    }
}

internal sealed partial class ModManager
{
    internal (string InstalledDirectory, ModPackage? Package, ModFiles? Files, string DataDirectory, ModInfo Info) GameTreeAuthorSource(
        Manifest manifest, string directory)
    {
        var source = _packages.Sources.GetValueOrDefault(directory);
        var installed = source?.Directory ?? directory;
        var files = source is not null ? ContentFiles(source) : null;
        return (installed, source?.Package, files, Path.Combine(_dataDirectory, manifest.Id), Info(manifest, installed));
    }
}
