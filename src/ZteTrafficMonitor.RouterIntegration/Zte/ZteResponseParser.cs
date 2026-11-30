using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace ZteTrafficMonitor.RouterIntegration.Zte;

/// <summary>One record (instance) of a ZTE data object: field name -> value (case-insensitive).</summary>
public sealed class ZteInstance : Dictionary<string, string>
{
    public ZteInstance()
        : base(StringComparer.OrdinalIgnoreCase)
    {
    }

    public string? Get(params string[] names)
    {
        foreach (var n in names)
        {
            if (TryGetValue(n, out var v) && !string.IsNullOrWhiteSpace(v))
            {
                return v.Trim();
            }
        }

        return null;
    }
}

/// <summary>Parsed response of a ZTE management endpoint.</summary>
public sealed class ZteDocument
{
    public string Format { get; set; } = "text";

    public string? ErrorString { get; set; }

    public string? ErrorType { get; set; }

    /// <summary>Text content of the XML root when it has no child elements (e.g. the login token).</summary>
    public string? RootText { get; set; }

    public Dictionary<string, List<ZteInstance>> Objects { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool LooksLikeLoginPage { get; set; }

    public bool IsSessionTimeout =>
        LooksLikeLoginPage
        || (ErrorString is not null && (ErrorString.Contains("SessionTimeout", StringComparison.OrdinalIgnoreCase)
                                        || ErrorString.Contains("NoLogin", StringComparison.OrdinalIgnoreCase)
                                        || ErrorString.Contains("NotLogin", StringComparison.OrdinalIgnoreCase)));

    public bool IsError =>
        ErrorString is not null && !string.Equals(ErrorString, "SUCC", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(ErrorString, "SUCCESS", StringComparison.OrdinalIgnoreCase);

    public int InstanceCount => Objects.Values.Sum(v => v.Count);

    public IEnumerable<(string ObjectName, ZteInstance Instance)> AllInstances()
    {
        foreach (var kv in Objects)
        {
            foreach (var inst in kv.Value)
            {
                yield return (kv.Key, inst);
            }
        }
    }
}

/// <summary>
/// Parses the two response styles used by ZTE web consoles: the "ajax_response_xml_root" XML
/// with ParaName/ParaValue pairs (classic menuData and many vueData tags) and JSON (vuejsonData,
/// login endpoints). Unknown shapes are kept as text so the diagnostic can still report them.
/// </summary>
public static partial class ZteResponseParser
{
    [GeneratedRegex(@"<(?<obj>OBJ_[A-Za-z0-9_]+)>(?<body>.*?)</\k<obj>>", RegexOptions.Singleline)]
    private static partial Regex ObjectBlock();

    [GeneratedRegex(@"<Instance>(?<body>.*?)</Instance>", RegexOptions.Singleline)]
    private static partial Regex InstanceBlock();

    [GeneratedRegex(@"<ParaName>(?<n>.*?)</ParaName>\s*<ParaValue>(?<v>.*?)</ParaValue>", RegexOptions.Singleline)]
    private static partial Regex ParaPair();

    [GeneratedRegex(@"<IF_ERRORSTR>(?<v>.*?)</IF_ERRORSTR>", RegexOptions.Singleline)]
    private static partial Regex ErrorStr();

    [GeneratedRegex(@"(?i)\bid\s*=\s*[""']?Frm_Username\b")]
    private static partial Regex UsernameField();

    [GeneratedRegex(@"(?i)\bid\s*=\s*[""']?Frm_Password\b")]
    private static partial Regex PasswordField();

    [GeneratedRegex(@"(?i)type\s*=\s*[""']?password\b")]
    private static partial Regex PasswordInput();

    /// <summary>
    /// True only for the router's login form itself. The console pages shown after a successful
    /// login also contain password inputs, "SessionTimeout" handling and logout code, so those
    /// alone must not count (on the H188A V6 they did, and made a working login look refused).
    /// </summary>
    public static bool IsLoginPage(string html) =>
        (UsernameField().IsMatch(html) && PasswordField().IsMatch(html))
        || (html.Contains("_tag=login_token", StringComparison.OrdinalIgnoreCase) && PasswordInput().IsMatch(html))
        || (html.Contains("loginsceneData", StringComparison.OrdinalIgnoreCase) && html.Contains("password", StringComparison.OrdinalIgnoreCase));

    public static ZteDocument Parse(string? body)
    {
        var doc = new ZteDocument();
        if (string.IsNullOrWhiteSpace(body))
        {
            doc.Format = "empty";
            return doc;
        }

        var trimmed = body.TrimStart('﻿', ' ', '\r', '\n', '\t');
        if (trimmed.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("<ajax_response_xml_root", StringComparison.OrdinalIgnoreCase))
        {
            doc.Format = "xml";
            ParseXml(trimmed, doc);
            return doc;
        }

        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            doc.Format = "json";
            ParseJson(trimmed, doc);
            return doc;
        }

        if (trimmed.StartsWith('<'))
        {
            doc.Format = "html";
            doc.LooksLikeLoginPage = IsLoginPage(trimmed);
            var err = ErrorStr().Match(trimmed);
            if (err.Success)
            {
                doc.ErrorString = System.Net.WebUtility.HtmlDecode(err.Groups["v"].Value.Trim());
            }

            return doc;
        }

        doc.Format = "text";
        return doc;
    }

    private static void ParseXml(string text, ZteDocument doc)
    {
        try
        {
            var x = XDocument.Parse(text, LoadOptions.None);
            var root = x.Root;
            if (root is null)
            {
                return;
            }

            if (!root.HasElements)
            {
                doc.RootText = root.Value.Trim();
                return;
            }

            foreach (var el in root.Elements())
            {
                var name = el.Name.LocalName;
                if (name.Equals("IF_ERRORSTR", StringComparison.OrdinalIgnoreCase))
                {
                    doc.ErrorString = el.Value.Trim();
                    continue;
                }

                if (name.Equals("IF_ERRORTYPE", StringComparison.OrdinalIgnoreCase))
                {
                    doc.ErrorType = el.Value.Trim();
                    continue;
                }

                if (name.StartsWith("IF_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var instances = new List<ZteInstance>();
                var instanceElements = el.Elements().Where(e => e.Name.LocalName.Equals("Instance", StringComparison.OrdinalIgnoreCase)).ToList();
                if (instanceElements.Count > 0)
                {
                    foreach (var ie in instanceElements)
                    {
                        instances.Add(ReadInstanceElement(ie));
                    }
                }
                else if (el.HasElements)
                {
                    // Object without <Instance> wrappers: treat the element itself as one instance.
                    instances.Add(ReadInstanceElement(el));
                }
                else
                {
                    var single = new ZteInstance { [name] = el.Value.Trim() };
                    instances.Add(single);
                    name = "_scalars";
                }

                if (!doc.Objects.TryGetValue(name, out var list))
                {
                    list = new List<ZteInstance>();
                    doc.Objects[name] = list;
                }

                list.AddRange(instances.Where(i => i.Count > 0));
            }
        }
        catch (XmlException)
        {
            ParseXmlWithRegex(text, doc);
        }
    }

    private static ZteInstance ReadInstanceElement(XElement instanceElement)
    {
        var inst = new ZteInstance();
        string? pendingName = null;
        foreach (var child in instanceElement.Elements())
        {
            var local = child.Name.LocalName;
            if (local.Equals("ParaName", StringComparison.OrdinalIgnoreCase))
            {
                pendingName = child.Value.Trim();
            }
            else if (local.Equals("ParaValue", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(pendingName))
                {
                    inst[pendingName] = child.Value;
                }

                pendingName = null;
            }
            else if (!child.HasElements)
            {
                inst[local] = child.Value;
            }
        }

        return inst;
    }

    private static void ParseXmlWithRegex(string text, ZteDocument doc)
    {
        var err = ErrorStr().Match(text);
        if (err.Success)
        {
            doc.ErrorString = System.Net.WebUtility.HtmlDecode(err.Groups["v"].Value.Trim());
        }

        foreach (Match obj in ObjectBlock().Matches(text))
        {
            var list = new List<ZteInstance>();
            foreach (Match ins in InstanceBlock().Matches(obj.Groups["body"].Value))
            {
                var inst = new ZteInstance();
                foreach (Match pair in ParaPair().Matches(ins.Groups["body"].Value))
                {
                    var n = System.Net.WebUtility.HtmlDecode(pair.Groups["n"].Value.Trim());
                    if (n.Length > 0)
                    {
                        inst[n] = System.Net.WebUtility.HtmlDecode(pair.Groups["v"].Value);
                    }
                }

                if (inst.Count > 0)
                {
                    list.Add(inst);
                }
            }

            if (list.Count > 0)
            {
                doc.Objects[obj.Groups["obj"].Value] = list;
            }
        }
    }

    private static void ParseJson(string text, ZteDocument doc)
    {
        try
        {
            using var json = JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            Flatten(json.RootElement, "_root", doc, 0);
            if (doc.Objects.TryGetValue("_root", out var rootList) && rootList.Count == 1)
            {
                var r = rootList[0];
                var err = r.Get("IF_ERRORSTR", "errorStr", "result");
                if (err is not null && r.ContainsKey("IF_ERRORSTR"))
                {
                    doc.ErrorString = err;
                }
            }
        }
        catch (JsonException)
        {
            doc.Format = "text";
        }
    }

    private static void Flatten(JsonElement element, string path, ZteDocument doc, int depth)
    {
        if (depth > 6)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var inst = new ZteInstance();
                foreach (var prop in element.EnumerateObject())
                {
                    switch (prop.Value.ValueKind)
                    {
                        case JsonValueKind.Object:
                            Flatten(prop.Value, prop.Name, doc, depth + 1);
                            break;
                        case JsonValueKind.Array:
                            Flatten(prop.Value, prop.Name, doc, depth + 1);
                            break;
                        case JsonValueKind.String:
                            inst[prop.Name] = prop.Value.GetString() ?? string.Empty;
                            break;
                        case JsonValueKind.Number:
                            inst[prop.Name] = prop.Value.GetRawText();
                            break;
                        case JsonValueKind.True:
                            inst[prop.Name] = "1";
                            break;
                        case JsonValueKind.False:
                            inst[prop.Name] = "0";
                            break;
                    }
                }

                if (inst.Count > 0)
                {
                    AddInstance(doc, path, inst);
                }

                break;
            }

            case JsonValueKind.Array:
            {
                foreach (var item in element.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object || item.ValueKind == JsonValueKind.Array)
                    {
                        Flatten(item, path, doc, depth + 1);
                    }
                }

                break;
            }
        }
    }

    private static void AddInstance(ZteDocument doc, string objectName, ZteInstance inst)
    {
        if (!doc.Objects.TryGetValue(objectName, out var list))
        {
            list = new List<ZteInstance>();
            doc.Objects[objectName] = list;
        }

        list.Add(inst);
    }

    /// <summary>Decodes JavaScript "\x41" escapes used by ZTE pages for the session token.</summary>
    public static string DecodeJsHexEscapes(string value)
    {
        if (!value.Contains("\\x", StringComparison.Ordinal))
        {
            return value;
        }

        var sb = new System.Text.StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 3 < value.Length && value[i + 1] == 'x'
                && Uri.IsHexDigit(value[i + 2]) && Uri.IsHexDigit(value[i + 3]))
            {
                sb.Append((char)Convert.ToInt32(value.Substring(i + 2, 2), 16));
                i += 3;
            }
            else
            {
                sb.Append(value[i]);
            }
        }

        return sb.ToString();
    }
}
