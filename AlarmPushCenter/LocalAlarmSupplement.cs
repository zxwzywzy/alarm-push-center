using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AlarmPushCenter;

// Optional, locally supplied engineering data. Never part of a public release.
// Match verified existing alarm identities before adding any project-specific rows.
internal static class LocalAlarmSupplement
{
    private const string Suffix = " @5%s@: @4%t#";

    private static string S(JsonNode? row, string key) => row?[key]?.GetValue<string>() ?? "";
    private static JsonObject[] Rows(JsonNode? node) => node?.AsArray().OfType<JsonObject>().ToArray() ?? [];
    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);
    private static string Prefix(JsonObject row)
    {
        var text = S(row, "text");
        var index = text.IndexOf(Suffix, StringComparison.Ordinal);
        if (index < 0 || !text.EndsWith('@')) throw new InvalidDataException("补充报警模板格式无效。");
        return text[..index];
    }
    private static bool Identity(JsonObject current, JsonObject patch) =>
        Same(S(current, "code"), S(patch, "code")) &&
        Same(S(current, "fb_number"), S(patch, "fb_number")) &&
        Same(S(current, "instance_name"), S(patch, "instance_name"));
    private static bool SameList(JsonObject a, JsonObject b) =>
        Same(S(a, "plc_name"), S(b, "plc_name")) && Same(S(a, "list_name"), S(b, "list_name"));
    private static bool Overlap(JsonObject a, JsonObject b)
    {
        if (!SameList(a, b)) return false;
        const NumberStyles styles = NumberStyles.Number;
        var culture = CultureInfo.InvariantCulture;
        if (!decimal.TryParse(S(a, "from"), styles, culture, out var af) ||
            !decimal.TryParse(S(a, "to"), styles, culture, out var at) ||
            !decimal.TryParse(S(b, "from"), styles, culture, out var bf) ||
            !decimal.TryParse(S(b, "to"), styles, culture, out var bt))
            throw new InvalidDataException("补充文本列表范围无效。");
        return af <= bt && bf <= at;
    }

    internal static int Apply(string configPath, string supplementPath)
    {
        if (!File.Exists(configPath) || !File.Exists(supplementPath)) return 0;
        var original = File.ReadAllBytes(configPath);
        var config = JsonNode.Parse(original)!.AsObject();
        var supplement = JsonNode.Parse(File.ReadAllText(supplementPath))!.AsObject();
        var templates = Rows(supplement["alarm_texts"]);
        var entries = Rows(supplement["alarm_text_lists"]);
        var project = S(supplement, "project");
        var anchors = templates.Where(t => !S(t, "code").StartsWith("ns=", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (project.Length == 0 || anchors.Length < 3 || entries.Length == 0)
            throw new InvalidDataException("补充报警文件缺少可验证的工程信息。");

        var sources = Rows(config["sources"]).Where(s => Same(S(s, "protocol"), "opcua_prodiag")).ToArray();
        var candidates = Rows(config["rules"]).Where(r =>
            sources.Any(s => Same(S(s, "id"), S(r, "source_id"))) &&
            Rows(r["alarm_text_lists"]).Any(t => Same(S(t, "plc_name"), project)) &&
            anchors.Count(p => Rows(r["alarm_texts"]).Any(t => Identity(t,p) &&
                (S(t,"text").TrimEnd() == Prefix(p) || S(t,"text") == S(p,"text")))) >= 3).ToArray();
        if (candidates.Length == 0) return 0; // Another project or a fresh installation: don't change it.
        if (candidates.Length != 1) throw new InvalidDataException("多个规则匹配补充报警文件，未修改配置。");
        var rule = candidates[0];
        var texts = rule["alarm_texts"]!.AsArray();
        var lists = rule["alarm_text_lists"]!.AsArray();
        var changed = 0;

        foreach (var patch in entries)
        {
            if (!Same(S(patch,"plc_name"), project)) throw new InvalidDataException("补充文本列表包含其他工程。");
            var conflicts = Rows(lists).Where(t => Overlap(t, patch)).ToArray();
            if (conflicts.Length > 0)
            {
                if (conflicts.Length == 1 && S(conflicts[0],"from") == S(patch,"from") &&
                    S(conflicts[0],"to") == S(patch,"to") && S(conflicts[0],"text") == S(patch,"text")) continue;
                throw new InvalidDataException("已有报警文本列表与补充文件冲突，原配置未改动。");
            }
            lists.Add(patch.DeepClone());
            changed++;
        }
        foreach (var patch in templates)
        {
            var prefix = Prefix(patch);
            var matches = Rows(texts).Where(t => Same(S(t,"code"), S(patch,"code")) &&
                (S(patch,"code").StartsWith("ns=", StringComparison.OrdinalIgnoreCase) || Same(S(t,"fb_number"), S(patch,"fb_number")))).ToArray();
            if (matches.Length > 1) throw new InvalidDataException("补充报警 ID 存在歧义，原配置未改动。");
            if (matches.Length == 1)
            {
                var current = matches[0];
                if (!Identity(current,patch)) continue;
                if (S(current,"text") == S(patch,"text")) continue;
                if (S(current,"text").TrimEnd() != prefix) continue; // Preserve a complete custom description.
                current["text"] = S(patch,"text");
                current["text_list_name"] = S(patch,"text_list_name");
                current["text_list_index"] = S(patch,"text_list_index");
                changed++;
            }
            else if (S(patch,"code").StartsWith("ns=",StringComparison.OrdinalIgnoreCase) &&
                !Rows(texts).Any(t => S(t,"text").TrimStart().StartsWith(prefix,StringComparison.Ordinal)))
            {
                // Only the captured runtime NodeIds can be added; never invent generated IDs.
                texts.Add(patch.DeepClone());
                changed++;
            }
        }
        if (changed == 0) return 0;
        var temporary = configPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var backup = configPath + ".before-local-alarm-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".bak";
        try
        {
            File.WriteAllText(temporary, config.ToJsonString(new JsonSerializerOptions
            { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            if (!File.ReadAllBytes(configPath).AsSpan().SequenceEqual(original))
                throw new IOException("配置正在被其他程序修改，未覆盖原配置。请关闭其他客户端后再启动。");
            File.Replace(temporary, configPath, backup);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return changed;
    }
}
