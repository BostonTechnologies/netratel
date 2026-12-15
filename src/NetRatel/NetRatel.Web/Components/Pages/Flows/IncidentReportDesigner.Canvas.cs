using System.Xml.Linq;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using NetRatel.Shared.Contracts.RatelDesk;

namespace NetRatel.Web.Components.Pages.Flows;

public partial class IncidentReportDesigner
{
    private XElement[] _blocks = [];
    private int _index, _textIndex;
    private bool _titleTarget;
    private int? _dragged;
    private string? _dragKind, _dragPath;
    private string? _parseError;
    private string _format = "";
    private string Body => _staff ? Definition.StaffHtml : Definition.PrimaryHtml;
    private XElement? Active => _blocks.ElementAtOrDefault(_index);
    private IEnumerable<IncidentReportField> AllowedFields => _fields.Where(f => !f.StaffOnly || _staff && !_titleTarget);
    private IEnumerable<IGrouping<string, IncidentReportField>> Groups => _fields.Where(f =>
        $"{f.Group} {f.Name} {f.Path} {f.Unit}".Contains(_search.Trim(), StringComparison.OrdinalIgnoreCase)).GroupBy(f => f.Group);

    private static readonly string[] Palette =
        ["Heading", "Paragraph", "Status", "Summary", "Grid", "Table", "Condition", "Divider", "History", "Source link"];

    private void ChooseAudience(bool staff)
    {
        _staff = staff;
        _titleTarget = false;
        SelectBlock(0);
        RefreshCanvas();
    }

    private void RefreshCanvas()
    {
        _parseError = null;
        try
        {
            var root = string.IsNullOrWhiteSpace(Body) ? new XElement("report") : IncidentReportRenderer.ParseFragment(Body);
            if (root.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value)))
                _parseError = "Wrap text in a heading or paragraph before switching to visual editing.";
            _blocks = root.Elements().ToArray();
            // An empty input must remain editable after Backspace, including a cleared table cell.
            foreach (var leaf in root.Descendants().Where(e => !e.Nodes().Any() &&
                e.Name.LocalName is "p" or "h2" or "h3" or "th" or "td" or "strong" or "em").ToArray())
                leaf.Add(new XText(""));
        }
        catch (ArgumentException error)
        {
            _blocks = [];
            _parseError = error.Message;
        }
        if (_index >= _blocks.Length) SelectBlock(Math.Max(0, _blocks.Length - 1));
    }

    private void RestoreStarter() => Edit(_draft with { Definition = IncidentReportRenderer.Starter(SourceKind) });

    private Task InspectAsync(ChangeEventArgs e) =>
        int.TryParse(e.Value?.ToString(), out var revision) ? LoadAsync(revision) : Task.CompletedTask;

    private void ChangeStyle(ChangeEventArgs e)
    {
        if (e.Value?.ToString() is "p" or "h2" or "h3")
            UpdateBlock(block => block.Name = e.Value.ToString()!);
    }

    private void Condition(ChangeEventArgs e) => UpdateBlock(block =>
        block.SetAttributeValue("data-if", string.IsNullOrEmpty(e.Value?.ToString()) ? null : e.Value));

    private void SelectBlock(int index)
    {
        _index = index;
        _textIndex = 0;
        _titleTarget = false;
        _format = "";
    }

    private void SetSubject(string text) =>
        Edit(_draft with { Definition = Definition with { Subject = text } });

    private void SetBody(string html) => Edit(_draft with
    {
        Definition = _staff ? Definition with { StaffHtml = html } : Definition with { PrimaryHtml = html }
    });

    private void CommitBlocks(IEnumerable<XElement> blocks) =>
        SetBody(string.Join('\n', blocks.Select(block => block.ToString(SaveOptions.DisableFormatting))));

    private void InsertBlock(string kind, int? before = null)
    {
        if (ReadOnly || _parseError is not null) return;
        var block = kind switch
        {
            "Heading" => new XElement("h3", "New section"),
            "Status" => new XElement("p", new XElement("strong", "{{alert.state}}")),
            "Summary" => new XElement("p", new XElement("strong", "{{alert.ruleName}}"), " · {{alert.condition}}"),
            "Grid" => new XElement("table", Row("Severity", "{{alert.severity}}"), Row("State", "{{alert.state}}")),
            "Table" => new XElement("table", new XElement("thead", new XElement("tr", new XElement("th", "Time"), new XElement("th", "Condition"))),
                new XElement("tbody", new XElement("tr", new XElement("td", "{{alert.observedAtUtc}}"), new XElement("td", "{{alert.condition}}")))),
            "Condition" => new XElement("p", new XAttribute("data-if", "alert.severity"), "Severity · {{alert.severity}}"),
            "Divider" => new XElement("hr"),
            "History" => new XElement("table", new XAttribute("data-history", "5")),
            "Source link" => new XElement("p", new XAttribute("data-if", "alert.occurrenceLink"), "{{alert.occurrenceLink}}"),
            _ => new XElement("p", "New paragraph")
        };
        Insert(block, before);
    }

    private static XElement Row(string label, string value) =>
        new("tr", new XElement("th", label), new XElement("td", value));

    private void Insert(XElement block, int? before = null)
    {
        var blocks = _blocks.ToList();
        var index = Math.Clamp(before ?? (_index + 1), 0, blocks.Count);
        blocks.Insert(index, block);
        SelectBlock(index);
        CommitBlocks(blocks);
    }

    private void Move(int from, int to)
    {
        if (ReadOnly || from < 0 || from >= _blocks.Length || to < 0 || to >= _blocks.Length || from == to) return;
        var blocks = _blocks.ToList();
        var moved = blocks[from];
        blocks.RemoveAt(from);
        blocks.Insert(to, moved);
        SelectBlock(to);
        CommitBlocks(blocks);
    }

    private void UpdateBlock(Action<XElement> change)
    {
        if (ReadOnly || Active is null) return;
        var next = new XElement(Active);
        change(next);
        CommitBlocks(_blocks.Select((block, i) => i == _index ? next : block));
    }

    private static IEnumerable<XText> Texts(XElement block) =>
        block.DescendantNodes().OfType<XText>().Where(node =>
            node.Parent?.Name.LocalName is "th" or "td" or "p" or "h2" or "h3" or "em" or "strong");

    private void EditText(int index, string value) => UpdateBlock(block =>
    {
        if (Texts(block).ElementAtOrDefault(index) is { } node) node.Value = value;
    });

    private void ToggleStyle(string tag) => UpdateBlock(block =>
    {
        if (Texts(block).ElementAtOrDefault(_textIndex) is not { Parent: { } parent } text) return;
        if (parent.Name.LocalName == tag) parent.ReplaceWith(parent.Nodes());
        else text.ReplaceWith(new XElement(tag, text.Value));
    });

    private void SetSpan(int index, string value) => UpdateBlock(block =>
        Texts(block).ElementAtOrDefault(index)?.Parent?.SetAttributeValue("colspan", value == "1" ? null : value));

    private string? Reason(string kind) => kind switch
    {
        "History" when SourceKind != "sensor" => "Only sensor reports have captured poll readings.",
        "History" when _blocks.Any(b => b.Attribute("data-history") is not null) => "A history table is already present.",
        "Source link" when !_staff => "Source relations are restricted to the staff report.",
        _ => null
    };

    private void BeginDrag(int? index = null, string? kind = null, string? path = null)
    {
        _dragged = index;
        _dragKind = kind;
        _dragPath = path;
    }

    private async Task DropAsync(int index)
    {
        if (_dragged is int from) Move(from, index);
        else if (_dragKind is { } kind && Reason(kind) is null) InsertBlock(kind, index);
        else if (_dragPath is { } path)
        {
            if (index != _index) SelectBlock(index);
            await InsertFieldAsync(path);
        }
        BeginDrag();
    }

    private async Task InsertFieldAsync(string path)
    {
        if (ReadOnly || !AllowedFields.Any(f => f.Path == path)) return;
        var field = _fields.First(f => f.Path == path);
        var suffix = field.Formats.Contains(_format) ? "|" + _format : "";
        var token = "{{" + path + suffix + "}}";
        if (_code && !_titleTarget)
        {
            if (_module is null || !await _module.InvokeAsync<bool>("insertReportField", _dialog, token))
                _error = "Wait for the HTML editor to finish loading and place the cursor in a text block.";
            return;
        }
        if (_titleTarget) SetSubject(Append(Definition.Subject, token));
        else if (Active is { } block && Texts(block).ElementAtOrDefault(_textIndex) is { } node)
            EditText(_textIndex, Append(node.Value, token));
        else if (_parseError is null) Insert(new XElement("p", token));
    }

    private static string Append(string value, string token) => string.IsNullOrWhiteSpace(value) ||
        value is "New paragraph" or "New section" ? token : value.TrimEnd() + " " + token;

    private static string Label(XElement block) => block.Name.LocalName switch
    {
        "h2" or "h3" => "Heading",
        "p" when block.Attribute("data-if") is not null => "Conditional section",
        "p" when block.Element("strong") is not null => "Summary",
        "hr" => "Divider",
        "table" when block.Attribute("data-history") is not null => "Recent readings",
        "table" => "Table",
        _ => "Paragraph"
    };

    private IEnumerable<(string Text, bool Field)> Caption(XElement block)
    {
        var title = BlockTitle(block);
        var position = 0;
        while (position < title.Length)
        {
            var open = title.IndexOf("{{", position, StringComparison.Ordinal);
            var close = open < 0 ? -1 : title.IndexOf("}}", open, StringComparison.Ordinal);
            if (close < 0) { yield return (title[position..], false); yield break; }
            if (open > position) yield return (title[position..open], false);
            var token = title[(open + 2)..close].Split('|', 2);
            var field = _fields.FirstOrDefault(f => f.Path == token[0]);
            yield return (field?.Name ?? token[0], true);
            position = close + 2;
        }
    }

    private static string BlockTitle(XElement block)
    {
        if (block.Attribute("data-history") is { } rows) return $"Latest {rows.Value} captured checks";
        if (block.Name == "table") return $"{block.Descendants("tr").Count()} rows · " +
            string.Join(" · ", block.Descendants("th").Take(3).Select(e => e.Value));
        if (block.Name == "hr") return "Horizontal rule";
        var text = block.Value.Trim();
        return text.Length == 0 ? "Empty text" : text;
    }

    private static string Frame(string html, bool dark)
    {
        // Only the validated fragment enters an opaque-origin frame. No scripts, links, storage,
        // form submissions, navigation permissions, document inheritance or remote content.
        var theme = dark ? "color-scheme:dark;--ink:#ebeff6;--dim:#b5c3d5;--line:#37465a;--bg:#151f2d;--row:#1d2b3c;--accent:#ffbe93"
            : "color-scheme:light;--ink:#182435;--dim:#4e6176;--line:#dce3eb;--bg:#fff;--row:#f5f8fb;--accent:#92400e";
        return """
            <!doctype html><html lang="en"><head><meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
            <meta name="viewport" content="width=device-width,initial-scale=1"><style>
            """ + ":root{" + theme + "}" + """
            *{box-sizing:border-box}body{margin:0;padding:18px;background:var(--bg);color:var(--ink);font:14px/1.5 system-ui,sans-serif;overflow-wrap:anywhere}
            h2,h3{font-size:18px;letter-spacing:-.02em;margin:0 0 10px}h3{font-size:16px}
            strong{color:var(--accent)}p{margin:0 0 12px}table{width:100%;border-collapse:collapse;margin:12px 0;font-size:13px}
            td,th{border-bottom:1px solid var(--line);padding:8px;text-align:left}th{color:var(--dim);font-weight:550}tr:nth-child(odd),thead{background:var(--row)}
            hr{margin:16px 0;border:none;border-top:1px solid var(--line)}
            </style></head><body>
            """ + html + "</body></html>";
    }
}
