using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIVory.Monitor.Transport;

/// <summary>
/// Removes secrets before a message leaves the process.
/// </summary>
internal static class Scrubber
{
    private const string Hidden = "[hidden]";

    private static readonly Regex SecretName = new(
        @"pass(word|wd|phrase)?$|pwd|secret|token|api_?key|access_?key|private_?key|credential|authorization|cookie|session_?id|dsn$|connection_?string",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly (Regex Pattern, string Replacement)[] SecretText =
    {
        (new Regex(@"(\b[a-z][a-z0-9+.-]*://[^\s:/@]*:)[^\s@/]+(@)", RegexOptions.IgnoreCase), "${1}" + Hidden + "${2}"),
        (new Regex(@"\b(bearer|basic)\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.IgnoreCase), "${1} " + Hidden),
        (new Regex(@"\b((?:password|passwd|pwd|secret|token|api_?key)[""']?\s*[=:]\s*[""']?)[^\s""'&,;}]+", RegexOptions.IgnoreCase), "${1}" + Hidden),
        (new Regex(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*"), Hidden),
        (new Regex(@"\b(?:sk|pk|rk|ghp|gho|ghs|glpat|xox[abpr]|aiv_mon|AKIA)[-_]?[A-Za-z0-9_-]{12,}"), Hidden),
        (new Regex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----.*?(?:-----END [A-Z ]*PRIVATE KEY-----|$)", RegexOptions.Singleline), Hidden),
    };

    internal static string ScrubText(string text) =>
        SecretText.Aggregate(text, (s, t) => t.Pattern.Replace(s, t.Replacement));

    /// <summary>
    /// Scrubs the node in place.
    /// </summary>
    internal static void Scrub(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            // A captured variable: {"name": ..., "value": ...}
            if (obj["name"] is JsonValue name && name.TryGetValue<string>(out var n) && SecretName.IsMatch(n) && obj.ContainsKey("value"))
            {
                Hide(obj);
                return;
            }

            foreach (var (key, child) in obj.ToList())
            {
                if (child == null) continue;
                if (!SecretName.IsMatch(key)) Visit(child, v => obj[key] = v);
                else if (child is JsonObject variable && variable.ContainsKey("value")) Hide(variable);
                else obj[key] = Hidden;
            }
        }
        else if (node is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++)
            {
                var index = i;
                if (array[index] is JsonNode item) Visit(item, v => array[index] = v);
            }
        }
    }

    private static void Visit(JsonNode child, System.Action<string> replace)
    {
        if (child is JsonValue value && value.TryGetValue<string>(out var text))
        {
            var clean = ScrubText(text);
            if (clean != text) replace(clean);
        }
        else
        {
            Scrub(child);
        }
    }

    private static void Hide(JsonObject variable)
    {
        variable["value"] = Hidden;
        variable.Remove("children");
    }
}
