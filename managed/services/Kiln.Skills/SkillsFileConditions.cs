// SPDX-License-Identifier: MIT
// Per-file "when" / "unless" condition evaluation for skills/*.json in managed Kiln.Skills (1.0, kiln#389).
// Matches native/services/skills/file_conditions.h + native/core/src/native_mods_semver.h (and Kiln.Host/SemVer.cs)
// so "trees" and "gameTree" files follow the exact same grammar and results.
using System.Globalization;
using System.Text.Json.Nodes;

namespace Kiln;

internal static class SkillsFileConditions
{
    internal readonly record struct EvalResult(bool Valid, bool Matched, bool HadConditions, string Summary);

    private static readonly HashSet<string> KnownLoaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "kiln", "native", "plugin", "emf", "eml", "shroudforge", "set",
        "greeneye", "flame", "shroudtopia", "enshwick", "shroudlink", "ember", "dllmod",
    };

    private static readonly HashSet<string> KnownFields = new(StringComparer.Ordinal)
    {
        "mod", "loader", "engine", "version", "installed", "side",
        "shroudforgeMod", "kilnMod", "emlMod", "emfMod", "nativeMod",
    };

    private sealed record Clause(string? ModId, string? Loader, string? VersionRaw, CondRange? Range, bool InstalledOnly, string? Side);

    internal static EvalResult Evaluate(JsonObject doc, IReadOnlyList<KnownModInfo> knownMods, ModSide processSide)
    {
        var whenClauses = new List<Clause>();
        var unlessClauses = new List<Clause>();
        if (!ParseList(doc, "when", whenClauses, out var err) || !ParseList(doc, "unless", unlessClauses, out err))
            return new EvalResult(false, false, true, err!);
        var had = whenClauses.Count > 0 || unlessClauses.Count > 0;
        if (!had) return new EvalResult(true, true, false, "");

        var met = new List<string>();
        foreach (var c in whenClauses)
        {
            if (!EvalClause(c, knownMods, processSide, out var detail))
                return new EvalResult(true, false, true, "when not met: " + detail);
            met.Add(detail);
        }
        foreach (var c in unlessClauses)
        {
            if (EvalClause(c, knownMods, processSide, out var detail))
                return new EvalResult(true, false, true, "unless matched: " + detail);
            met.Add($"not ({Describe(c)})");
        }
        return new EvalResult(true, true, true, string.Join("; ", met));
    }

    private static string Describe(Clause c)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(c.ModId))
        {
            var s = (string.IsNullOrEmpty(c.Loader) ? "" : c.Loader + ":") + c.ModId;
            if (!string.IsNullOrEmpty(c.VersionRaw)) s += " " + c.VersionRaw;
            if (c.InstalledOnly) s += " (installed)";
            parts.Add(s);
        }
        if (!string.IsNullOrEmpty(c.Side)) parts.Add("side=" + c.Side);
        return string.Join(", ", parts);
    }

    private static bool ParseList(JsonObject doc, string key, List<Clause> output, out string? error)
    {
        error = null;
        if (!doc.TryGetPropertyValue(key, out var node)) return true;
        if (node is JsonObject obj)
        {
            if (!ParseClause(obj, out var c, out var err)) { error = $"{key}: {err}"; return false; }
            output.Add(c!);
            return true;
        }
        if (node is JsonArray arr)
        {
            for (var i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject item) { error = $"{key}[{i}]: condition entry must be a JSON object"; return false; }
                if (!ParseClause(item, out var c, out var err)) { error = $"{key}[{i}]: {err}"; return false; }
                output.Add(c!);
            }
            return true;
        }
        error = $"\"{key}\" must be a condition object or an array of condition objects";
        return false;
    }

    private static bool ParseClause(JsonObject obj, out Clause? clause, out string? error)
    {
        clause = null;
        error = null;
        foreach (var (k, _) in obj)
            if (!KnownFields.Contains(k)) { error = $"unknown condition field \"{k}\""; return false; }

        string? modId = null;
        string? loader = null;

        bool TakeShorthand(string field, string loaderName, out string? err)
        {
            err = null;
            if (!obj.TryGetPropertyValue(field, out var n)) return true;
            if (n is not JsonValue v || !v.TryGetValue<string>(out var s) || string.IsNullOrEmpty(s))
            {
                err = $"\"{field}\" must be a non-empty mod id string";
                return false;
            }
            if (modId is not null) { err = "condition names more than one mod key"; return false; }
            loader = loaderName;
            modId = s;
            return true;
        }

        if (obj.TryGetPropertyValue("mod", out var modNode))
        {
            if (modNode is not JsonValue v || !v.TryGetValue<string>(out var raw) || string.IsNullOrEmpty(raw))
            {
                error = "\"mod\" must be a non-empty string";
                return false;
            }
            var colon = raw.IndexOf(':');
            if (colon > 0 && colon + 1 < raw.Length && KnownLoaders.Contains(raw[..colon]))
            {
                loader = raw[..colon].ToLowerInvariant();
                modId = raw[(colon + 1)..];
            }
            else modId = raw;
        }
        if (!TakeShorthand("shroudforgeMod", "shroudforge", out error)) return false;
        if (!TakeShorthand("kilnMod", "kiln", out error)) return false;
        if (!TakeShorthand("emlMod", "eml", out error)) return false;
        if (!TakeShorthand("emfMod", "emf", out error)) return false;
        if (!TakeShorthand("nativeMod", "native", out error)) return false;

        foreach (var lf in new[] { "loader", "engine" })
        {
            if (!obj.TryGetPropertyValue(lf, out var ln)) continue;
            if (ln is not JsonValue v || !v.TryGetValue<string>(out var s) || string.IsNullOrEmpty(s))
            {
                error = $"\"{lf}\" must be a non-empty loader name";
                return false;
            }
            var low = s.ToLowerInvariant();
            if (!KnownLoaders.Contains(low)) { error = $"unknown loader \"{low}\""; return false; }
            if (loader is not null && !string.Equals(loader, low, StringComparison.OrdinalIgnoreCase))
            {
                error = $"conflicting loaders \"{loader}\" and \"{low}\"";
                return false;
            }
            loader = low;
        }

        string? versionRaw = null;
        CondRange? range = null;
        if (obj.TryGetPropertyValue("version", out var vn))
        {
            if (vn is not JsonValue v || !v.TryGetValue<string>(out var s) || string.IsNullOrEmpty(s))
            {
                error = "\"version\" must be a non-empty version range string";
                return false;
            }
            if (!CondRange.TryParse(s, out var parsedRange, out var rerr))
            {
                error = $"invalid version range \"{s}\": {rerr}";
                return false;
            }
            versionRaw = s;
            range = parsedRange;
        }

        var hasInstalledField = false;
        var installedOnly = false;
        if (obj.TryGetPropertyValue("installed", out var ins))
        {
            if (ins is not JsonValue v || !v.TryGetValue<bool>(out var b))
            {
                error = "\"installed\" must be true or false";
                return false;
            }
            hasInstalledField = true;
            installedOnly = b;
        }

        string? side = null;
        if (obj.TryGetPropertyValue("side", out var sn))
        {
            if (sn is not JsonValue v || !v.TryGetValue<string>(out var s))
            {
                error = "\"side\" must be \"client\" or \"server\"";
                return false;
            }
            side = s.ToLowerInvariant();
            if (side is not ("client" or "server")) { error = "\"side\" must be \"client\" or \"server\""; return false; }
        }

        if (modId is null && side is null)
        {
            error = "condition must specify a mod (\"mod\", \"shroudforgeMod\", ...) or \"side\"";
            return false;
        }
        if (modId is null && (loader is not null || versionRaw is not null || hasInstalledField))
        {
            error = "\"loader\", \"version\", and \"installed\" require a mod id";
            return false;
        }
        clause = new Clause(modId, loader, versionRaw, range, installedOnly, side);
        return true;
    }

    private static bool EvalClause(Clause c, IReadOnlyList<KnownModInfo> mods, ModSide processSide, out string detail)
    {
        var isServer = processSide != ModSide.Client;
        if (c.Side is not null)
        {
            var wantServer = c.Side == "server";
            if (wantServer != isServer)
            {
                detail = $"side is {(isServer ? "server" : "client")}, expected {c.Side}";
                return false;
            }
        }
        if (c.ModId is null)
        {
            detail = "side=" + c.Side;
            return true;
        }

        bool VersionMatches(KnownModInfo m)
        {
            if (c.Range is null || c.Range.IsAny) return true;
            return !string.IsNullOrEmpty(m.Version) && CondSemVer.TryParse(m.Version, out var mv) && c.Range.Satisfies(mv);
        }

        KnownModInfo? bestInstalled = null;
        KnownModInfo? bestInstalledMatch = null;
        KnownModInfo? bestEnabled = null;
        KnownModInfo? bestEnabledMatch = null;
        foreach (var m in mods)
        {
            if (c.Loader is not null)
            {
                var loaderMatch = string.Equals(m.LoaderName, c.Loader, StringComparison.OrdinalIgnoreCase) ||
                                  string.Equals(ModLoaderNames.NameOf(m.Loader), c.Loader, StringComparison.OrdinalIgnoreCase);
                if (!loaderMatch) continue;
            }
            if (!ModLoaderNames.MatchesId(m, c.ModId)) continue;
            var vm = VersionMatches(m);
            if (m.IsInstalled)
            {
                bestInstalled ??= m;
                if (vm && bestInstalledMatch is null) bestInstalledMatch = m;
            }
            if (m.IsInstalled && m.IsEnabled)
            {
                bestEnabled ??= m;
                if (vm && bestEnabledMatch is null)
                {
                    bestEnabledMatch = m;
                    break;
                }
            }
        }

        var target = (string.IsNullOrEmpty(c.Loader) ? "" : c.Loader + ":") + c.ModId;
        var chosen = c.InstalledOnly
            ? (bestEnabledMatch ?? bestInstalledMatch ?? bestEnabled ?? bestInstalled)
            : (bestEnabledMatch ?? bestEnabled);
        if (chosen is null)
        {
            detail = !c.InstalledOnly && bestInstalled is not null
                ? $"{target} is installed ({(string.IsNullOrEmpty(bestInstalled.Version) ? "no version" : bestInstalled.Version)}) but not enabled"
                : $"{target} is not {(c.InstalledOnly ? "installed" : "enabled")}";
            return false;
        }
        if (c.Range is not null && !c.Range.IsAny)
        {
            if (string.IsNullOrEmpty(chosen.Version) || !CondSemVer.TryParse(chosen.Version, out var mv))
            {
                detail = $"{target} has version \"{chosen.Version}\", which does not match {c.VersionRaw}";
                return false;
            }
            if (!c.Range.Satisfies(mv))
            {
                detail = $"{target} is version {chosen.Version}, does not match {c.VersionRaw}";
                return false;
            }
        }
        var ln = string.IsNullOrEmpty(chosen.LoaderName) ? ModLoaderNames.NameOf(chosen.Loader) : chosen.LoaderName;
        var ver = string.IsNullOrEmpty(chosen.Version) ? "" : " " + chosen.Version;
        detail = $"{ln}:{chosen.Id}{ver} {(chosen.IsEnabled ? "is enabled" : "is installed")}";
        return true;
    }

    // ---- Exact mirror of managed/Kiln.Host/SemVer.cs & native/core/src/native_mods_semver.h ----
    private readonly struct CondSemVer : IComparable<CondSemVer>
    {
        private static readonly string[] NoPre = [];
        private readonly string[]? _pre;

        public CondSemVer(int major, int minor, int patch, string[]? pre = null)
        {
            Major = major;
            Minor = minor;
            Patch = patch;
            _pre = pre ?? NoPre;
        }

        public int Major { get; }
        public int Minor { get; }
        public int Patch { get; }
        public string[] Pre => _pre ?? NoPre;
        public bool IsPrerelease => Pre.Length > 0;
        public CondSemVer Lowest => new(Major, Minor, Patch, ["0"]);

        public static bool TryParse(string? text, out CondSemVer version)
        {
            version = default;
            if (!TryParsePartial(text, out var parts, out var count, out var pre, out var wildcard) || count == 0 || wildcard)
                return false;
            version = new CondSemVer(parts[0], count > 1 ? parts[1] : 0, count > 2 ? parts[2] : 0, pre);
            return true;
        }

        public static bool TryParsePartial(string? text, out int[] parts, out int count, out string[] pre, out bool wildcard)
        {
            parts = [0, 0, 0];
            count = 0;
            pre = NoPre;
            wildcard = false;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var s = text.Trim();
            if (s[0] is 'v' or 'V') s = s[1..];
            var plus = s.IndexOf('+');
            if (plus >= 0)
            {
                var build = s[(plus + 1)..];
                if (build.Length == 0 || !build.Split('.').All(IsIdentifier)) return false;
                s = s[..plus];
            }
            var dash = s.IndexOf('-');
            if (dash >= 0)
            {
                var p = s[(dash + 1)..].Split('.');
                if (p.Length == 0 || !p.All(IsIdentifier)) return false;
                if (p.Any(x => x.Length > 1 && x[0] == '0' && x.All(char.IsAsciiDigit))) return false;
                pre = p;
                s = s[..dash];
            }
            var nums = s.Split('.');
            if (nums.Length is 0 or > 3) return false;
            for (var i = 0; i < nums.Length; i++)
            {
                var n = nums[i];
                if (n is "x" or "X" or "*") { wildcard = true; continue; }
                if (wildcard) return false;
                if (n.Length == 0 || !n.All(char.IsAsciiDigit) || (n.Length > 1 && n[0] == '0')) return false;
                if (!int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out parts[i])) return false;
                count = i + 1;
            }
            if (wildcard && pre.Length > 0) return false;
            return true;
        }

        private static bool IsIdentifier(string s) => s.Length > 0 && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
        private static bool IsNumeric(string s) => s.Length > 0 && s.All(char.IsAsciiDigit);

        private static int CompareNumeric(string a, string b)
        {
            a = a.TrimStart('0');
            b = b.TrimStart('0');
            var c = a.Length.CompareTo(b.Length);
            return c != 0 ? c : string.CompareOrdinal(a, b);
        }

        public int CompareTo(CondSemVer other)
        {
            var c = Major.CompareTo(other.Major);
            if (c == 0) c = Minor.CompareTo(other.Minor);
            if (c == 0) c = Patch.CompareTo(other.Patch);
            if (c != 0) return c;
            var a = Pre;
            var b = other.Pre;
            if (a.Length == 0 || b.Length == 0) return b.Length.CompareTo(a.Length);
            for (var i = 0; i < Math.Min(a.Length, b.Length); i++)
            {
                var an = IsNumeric(a[i]);
                var bn = IsNumeric(b[i]);
                c = an && bn ? CompareNumeric(a[i], b[i]) : an ? -1 : bn ? 1 : string.CompareOrdinal(a[i], b[i]);
                if (c != 0) return c;
            }
            return a.Length.CompareTo(b.Length);
        }
    }

    private sealed class CondRange
    {
        private enum Op { Eq, Gt, Ge, Lt, Le }

        private readonly record struct Comparator(Op Op, CondSemVer Version)
        {
            public bool Test(CondSemVer v) => Op switch
            {
                Op.Eq => v.CompareTo(Version) == 0,
                Op.Gt => v.CompareTo(Version) > 0,
                Op.Ge => v.CompareTo(Version) >= 0,
                Op.Lt => v.CompareTo(Version) < 0,
                _ => v.CompareTo(Version) <= 0,
            };
        }

        private readonly record struct PartialVersion(int Major, int Minor, int Patch, int Count, string[] Pre, bool Wildcard)
        {
            public CondSemVer Floor => new(Major, Minor, Patch, Pre);
            public CondSemVer Next => Count switch
            {
                1 => new CondSemVer(Major + 1, 0, 0),
                2 => new CondSemVer(Major, Minor + 1, 0),
                _ => new CondSemVer(Major, Minor, Patch + 1),
            };
        }

        private readonly List<List<Comparator>> _sets;
        private CondRange(List<List<Comparator>> sets) => _sets = sets;

        public static CondRange Any { get; } = new([[]]);
        public bool IsAny => _sets.Exists(s => s.Count == 0);
        public bool Satisfies(CondSemVer v) => _sets.Exists(set => set.TrueForAll(c => c.Test(v)));

        public static bool TryParse(string? text, out CondRange range, out string error)
        {
            range = Any;
            error = "";
            var s = (text ?? "").Trim();
            if (s.Length == 0 || s == "*") return true;
            var sets = new List<List<Comparator>>();
            foreach (var alt in s.Split("||"))
            {
                var part = alt.Trim();
                if (part.Length == 0)
                {
                    error = $"version range '{s}': empty alternative";
                    return false;
                }
                if (part[0] is '[' or '(')
                {
                    if (!ParseIntervals(part, sets, out error)) return false;
                    continue;
                }
                var set = new List<Comparator>();
                if (!ParseComparators(part, set, out error))
                {
                    error = $"version range '{s}': {error}";
                    return false;
                }
                sets.Add(set);
            }
            range = new CondRange(sets);
            return true;
        }

        private static bool ParseComparators(string part, List<Comparator> set, out string error)
        {
            error = "";
            var tokens = part.Replace(",", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            for (var i = 0; i < tokens.Count - 1; i++)
                if (tokens[i] is ">=" or "<=" or ">" or "<" or "=" or "^" or "~")
                {
                    tokens[i] += tokens[i + 1];
                    tokens.RemoveAt(i + 1);
                }
            for (var i = 0; i < tokens.Count; i++)
            {
                if (i + 2 < tokens.Count && tokens[i + 1] == "-")
                {
                    if (!Partial(tokens[i], out var lo) || !Partial(tokens[i + 2], out var hi))
                    {
                        error = $"bad hyphen range '{tokens[i]} - {tokens[i + 2]}'";
                        return false;
                    }
                    set.Add(new Comparator(Op.Ge, lo.Floor));
                    set.Add(hi.Count == 3 ? new Comparator(Op.Le, hi.Floor) : new Comparator(Op.Lt, hi.Next.Lowest));
                    i += 2;
                    continue;
                }
                if (!ParseOne(tokens[i], set, out error)) return false;
            }
            return true;
        }

        private static bool ParseOne(string token, List<Comparator> set, out string error)
        {
            error = "";
            var op = token.StartsWith(">=", StringComparison.Ordinal) || token.StartsWith("<=", StringComparison.Ordinal) ? token[..2]
                : token.Length > 0 && token[0] is '>' or '<' or '=' or '^' or '~' ? token[..1] : "";
            var rest = token[op.Length..];
            if (op == "~" && rest.StartsWith('>')) rest = rest[1..];
            if (!Partial(rest, out var p))
            {
                error = $"'{token}' is not a version or comparator";
                return false;
            }
            if (p.Count == 0)
            {
                if (op is "<" or ">") set.Add(new Comparator(Op.Lt, new CondSemVer(0, 0, 0).Lowest));
                return true;
            }
            if (op == "" && p.Wildcard) op = "=";
            switch (op)
            {
                case "" or "^":
                {
                    set.Add(new Comparator(Op.Ge, p.Floor));
                    CondSemVer upper;
                    if (p.Major > 0 || p.Count == 1) upper = new CondSemVer(p.Major + 1, 0, 0);
                    else if (p.Minor > 0 || p.Count == 2) upper = new CondSemVer(0, p.Minor + 1, 0);
                    else upper = new CondSemVer(0, 0, p.Patch + 1);
                    set.Add(new Comparator(Op.Lt, upper.Lowest));
                    break;
                }
                case "~":
                    set.Add(new Comparator(Op.Ge, p.Floor));
                    set.Add(new Comparator(Op.Lt, (p.Count == 1 ? new CondSemVer(p.Major + 1, 0, 0) : new CondSemVer(p.Major, p.Minor + 1, 0)).Lowest));
                    break;
                case "=":
                    if (p.Count == 3) set.Add(new Comparator(Op.Eq, p.Floor));
                    else
                    {
                        set.Add(new Comparator(Op.Ge, p.Floor));
                        set.Add(new Comparator(Op.Lt, p.Next.Lowest));
                    }
                    break;
                case ">=":
                    set.Add(new Comparator(Op.Ge, p.Floor));
                    break;
                case ">":
                    set.Add(p.Count == 3 ? new Comparator(Op.Gt, p.Floor) : new Comparator(Op.Ge, p.Next.Lowest));
                    break;
                case "<":
                    set.Add(new Comparator(Op.Lt, p.Floor.IsPrerelease ? p.Floor : p.Floor.Lowest));
                    break;
                case "<=":
                    set.Add(p.Count == 3 ? new Comparator(Op.Le, p.Floor) : new Comparator(Op.Lt, p.Next.Lowest));
                    break;
            }
            return true;
        }

        private static bool ParseIntervals(string text, List<List<Comparator>> sets, out string error)
        {
            error = "";
            var i = 0;
            var added = 0;
            while (i < text.Length)
            {
                while (i < text.Length && (text[i] == ',' || char.IsWhiteSpace(text[i]))) i++;
                if (i >= text.Length) break;
                if (text[i] is not ('[' or '('))
                {
                    error = $"version range '{text}': expected '[' or '(' at {i}";
                    return false;
                }
                var close = text.IndexOfAny([']', ')'], i);
                if (close < 0)
                {
                    error = $"version range '{text}': unclosed interval";
                    return false;
                }
                var lowerInclusive = text[i] == '[';
                var upperInclusive = text[close] == ']';
                var body = text[(i + 1)..close];
                var comma = body.IndexOf(',');
                var set = new List<Comparator>();
                if (comma < 0)
                {
                    if (!lowerInclusive || !upperInclusive || !CondSemVer.TryParse(body, out var exact))
                    {
                        error = $"version range '{text}': '[{body}]' must be an exact version in square brackets";
                        return false;
                    }
                    set.Add(new Comparator(Op.Eq, exact));
                }
                else
                {
                    var lo = body[..comma].Trim();
                    var hi = body[(comma + 1)..].Trim();
                    if (lo.Length > 0)
                    {
                        if (!CondSemVer.TryParse(lo, out var l))
                        {
                            error = $"version range '{text}': bad lower bound '{lo}'";
                            return false;
                        }
                        set.Add(new Comparator(lowerInclusive ? Op.Ge : Op.Gt, l));
                    }
                    if (hi.Length > 0)
                    {
                        if (!CondSemVer.TryParse(hi, out var h))
                        {
                            error = $"version range '{text}': bad upper bound '{hi}'";
                            return false;
                        }
                        set.Add(upperInclusive ? new Comparator(Op.Le, h) : new Comparator(Op.Lt, h.IsPrerelease ? h : h.Lowest));
                    }
                }
                sets.Add(set);
                added++;
                i = close + 1;
            }
            if (added == 0)
            {
                error = $"version range '{text}': no interval";
                return false;
            }
            return true;
        }

        private static bool Partial(string text, out PartialVersion p)
        {
            p = default;
            if (!CondSemVer.TryParsePartial(text, out var parts, out var count, out var pre, out var wildcard)) return false;
            p = new PartialVersion(parts[0], parts[1], parts[2], count, pre, wildcard);
            return true;
        }
    }
}
