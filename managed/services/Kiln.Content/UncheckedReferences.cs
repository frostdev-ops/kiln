// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
namespace Kiln;

/// <summary>The references in a server's content state whose target Kiln could not confirm (a rule writes them since 0.2.0-dev.33.33, docs/kiln/services/gamedata.md).
/// A client with an older Kiln refuses such a reference, and one refused value fails the whole state there. So they travel apart, under a key no Kiln reads as
/// content: an older client keeps its own value there and takes the rest, this one puts them back in their place first.</summary>
internal static class UncheckedReferences
{
    /// <summary>In the exported document: section -> entry -> the paths (kiln.content gd_export). In the one sent: section -> entry -> path -> value.</summary>
    internal const string Key = "@unchecked";

    /// <summary>Server: the exported document with the listed values moved under <see cref="Key"/> (an entry left with nothing is left out). Without any, the
    /// document as it was, byte for byte. The balancing table's stay: a peer without balance gets a document without that section.</summary>
    internal static string Apart(string json)
    {
        if (!json.Contains("\"" + Key + "\"", StringComparison.Ordinal) || JsonNode.Parse(json) is not JsonObject doc) return json;
        if (!doc.Remove(Key, out var node) || node is not JsonObject lists) return doc.ToJsonString();
        var apart = new JsonObject();
        foreach (var (section, entries) in lists)
        {
            if (section == "balance" || doc[section] is not JsonObject from || entries is not JsonObject) continue;
            foreach (var (id, paths) in entries.AsObject())
            {
                if (from[id] is not JsonObject body || paths is not JsonArray) continue;
                foreach (var listed in paths.AsArray())
                {
                    if ((string?)listed is not { } path || !body.Remove(path, out var value)) continue;
                    if (apart[section] is not JsonObject to) apart[section] = to = new JsonObject();
                    if (to[id] is not JsonObject moved)
                    {
                        to[id] = moved = new JsonObject();
                        foreach (var (k, v) in body)
                            if (k.StartsWith('@')) moved[k] = v?.DeepClone();
                    }
                    moved[path] = value;
                }
                if (body.All(x => x.Key.StartsWith('@'))) from.Remove(id);
            }
            if (from.Count == 0) doc.Remove(section);
        }
        if (apart.Count > 0) doc[Key] = apart;
        return doc.ToJsonString();
    }

    /// <summary>Client: the values under <see cref="Key"/> back in their sections.</summary>
    internal static void Back(JsonObject doc)
    {
        if (!doc.Remove(Key, out var node) || node is not JsonObject apart) return;
        foreach (var (section, entries) in apart)
        {
            if (section.StartsWith('@') || entries is not JsonObject) continue;
            if (doc[section] is not JsonObject to)
            {
                if (doc.ContainsKey(section)) continue;
                doc[section] = to = new JsonObject();
            }
            foreach (var (id, values) in entries.AsObject())
            {
                if (values is not JsonObject moved) continue;
                if (to[id] is not JsonObject body)
                {
                    if (to.ContainsKey(id)) continue;
                    to[id] = body = new JsonObject();
                }
                foreach (var (path, value) in moved) body.TryAdd(path, value?.DeepClone());
            }
        }
    }
}
