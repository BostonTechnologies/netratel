using System.Text;
using System.Xml;
using System.Xml.Linq;
using AutomationTrace.Contracts;
using NetRatel.Shared.Security;

namespace NetRatel.Shared.Contracts.RatelDesk;

/// <summary>
/// Compiler for the v1 incident report language. No HTML parser recovery, executable expressions,
/// raw substitutions, unrestricted attributes, user URLs or reads outside the admitted snapshot.
/// </summary>
public static partial class IncidentReportRenderer
{
    private const int MaxFragment = 16_384;
    private const int MaxText = 12_000;

    public static IReadOnlyList<string> Validate(IncidentReportDefinition definition)
    {
        try
        {
            // Hidden blocks still undergo audience, path, format, structure and literal validation.
            _ = Preview(definition);
            return [];
        }
        catch (ArgumentException error)
        {
            return [error.Message];
        }
    }

    public static IncidentReportRendering Preview(IncidentReportDefinition definition, string? sample = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var (context, evidence) = Sample(definition.SourceKind, sample);
        return Render(definition, context, evidence);
    }

    public static IncidentReportRendering Render(IncidentReportDefinition definition, AutomationIncidentContext context,
        IncidentReportEvidence? evidence = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(context);
        if (definition.SchemaVersion != 1 || context.SchemaVersion != AutomationTraceContract.AlertContextVersion ||
            definition.SourceKind != context.SourceKind || context.SourceKind switch
            {
                "sensor" => context is not { Sensor: not null, Monitoring: null },
                "monitoring" => context is not { Sensor: null, Monitoring: not null },
                _ => true
            })
            throw new ArgumentException("Choose an alert report for the same source and schema as the action.");

        if (definition.Subject is not { Length: > 0 and <= 512 } subject || subject.Any(char.IsControl) ||
            subject.AsSpan().ContainsAny('<', '>'))
            throw new ArgumentException("Use a single plain-text subject up to 512 characters.");
        if (evidence?.Readings is { Count: > 10 })
            throw new ArgumentException("Report history is limited to ten captured readings.");

        var bindings = Bind(context, evidence);
        var diagnostics = new HashSet<string>(StringComparer.Ordinal);
        var title = Normalize(new Writer(bindings, diagnostics, null, "Subject", false).Expand(subject, true));
        EnsureSafe(title);
        if (title.Length is 0 or > 256)
            throw new ArgumentException("The rendered subject must contain 1 to 256 characters.");
        var customer = new Writer(bindings, diagnostics, evidence?.Readings, "Customer", false).Render(definition.PrimaryHtml);
        var staff = new Writer(bindings, diagnostics, evidence?.Readings, "Staff", true).Render(definition.StaffHtml);
        return new(title, customer.Html, customer.Text, staff.Html, staff.Text, diagnostics.Order(StringComparer.Ordinal).ToArray());
    }

    /// <summary>Structural parse only, for editing. Never display the resulting fragment as markup.</summary>
    public static XElement ParseFragment(string source)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > MaxFragment || Encoding.UTF8.GetByteCount(source) > MaxFragment)
            throw new ArgumentException("Each audience needs a report body up to 16 KiB.");
        using var text = new StringReader("<report>" + source + "</report>");
        using var reader = XmlReader.Create(text, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxFragment + 32
        });
        try
        {
            var root = XElement.Load(reader, LoadOptions.PreserveWhitespace);
            var count = 0;
            foreach (var node in root.DescendantNodes())
            {
                if (node is XElement element)
                {
                    if (++count > 512 || element.Ancestors().Take(13).Count() > 12)
                        throw new ArgumentException("Use at most 512 elements and 12 levels.");
                    if (element.Name.Namespace != XNamespace.None || element.Attributes().Any(a =>
                            a.IsNamespaceDeclaration || a.Name.Namespace != XNamespace.None))
                        throw new ArgumentException("Namespaced markup is not supported.");
                }
                else if (node is not XText || node is XCData)
                    throw new ArgumentException("Only elements and plain text are supported.");
            }
            return root;
        }
        catch (XmlException error)
        {
            throw new ArgumentException($"Check markup near line {error.LineNumber}. Close each tag and escape literal ampersands.", error);
        }
    }

    private static string Normalize(string value) => string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static void EnsureSafe(string value)
    {
        if (value != OperatorOutputRedactor.Redact(value) || SensitiveText().IsMatch(value) ||
            value.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
            throw new ArgumentException("Remove credentials, addresses and external links. Use the authorized source relations instead.");
    }

    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?i)://|www\.|\b(?:password|passwd|pwd|credential|secret|token|authorization|api[_ -]?key|cookie|client_secret|app_password|access_token|refresh_token)\s*[:=]|\b(?:host|username|user\s+id|database)\s*=|\bbearer\s+\S+|\b(?:\d{1,3}\.){3}\d{1,3}\b|(?:\b[\w-]+\.)+[a-z]{2,}\b|(?:javascript|data|mailto|file):\S|</?[a-z][^>]*>|\{\{|\}\}",
        System.Text.RegularExpressions.RegexOptions.NonBacktracking | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex SensitiveText();

    private sealed class Writer(IReadOnlyDictionary<string, Binding> bindings, HashSet<string> diagnostics,
        IReadOnlyList<IncidentReportReading>? readings, string audience, bool staff)
    {
        private int _tokens;
        private int _history;
        private int _characters;

        public (string Html, string Text) Render(string source)
        {
            var result = new XElement("report");
            var template = ParseFragment(source);
            // An optional block can be absent from every available preview sample.
            // Validate its literals now, before the draft is persisted or published.
            EnsureSafe(Normalize(string.Join(' ', template.Descendants()
                .Where(e => e.Name.LocalName is "p" or "h2" or "h3" or "th" or "td")
                .Select(e => WithoutBindings(e.Value)))));
            foreach (var node in template.Nodes())
                Write(result, node, true);
            var html = string.Concat(result.Elements().Select(e => e.ToString(SaveOptions.DisableFormatting)));
            var plain = Normalize(string.Join(' ', result.DescendantNodes().OfType<XText>().Select(t => t.Value)));
            if (plain.Length is 0 or > MaxText || html.Length > MaxFragment || Encoding.UTF8.GetByteCount(html) > MaxFragment ||
                result.Descendants().Take(513).Count() > 512)
                throw new ArgumentException($"{audience} output needs visible text and must fit 16 KiB of HTML, 12,000 text characters and 512 elements.");
            EnsureSafe(plain);
            // Inline formatting cannot be used to split an address or secret. Block boundaries
            // still separate sentences and cells, as they do in the delivered message.
            EnsureSafe(Normalize(string.Join(' ', result.Descendants()
                .Where(e => e.Name.LocalName is "p" or "h2" or "h3" or "th" or "td").Select(e => e.Value))));
            return (html, plain);
        }

        private static string WithoutBindings(string value)
        {
            var output = new StringBuilder();
            var offset = 0;
            while (value.IndexOf("{{", offset, StringComparison.Ordinal) is var start && start >= 0)
            {
                var end = value.IndexOf("}}", start, StringComparison.Ordinal);
                if (end < 0) break;
                output.Append(value, offset, start - offset).Append("field");
                offset = end + 2;
            }
            return output.Append(value, offset, value.Length - offset).ToString();
        }

        private void Write(XElement parent, XNode node, bool visible)
        {
            var container = parent.Name.LocalName;
            if (node is XText text)
            {
                if (container is "report" or "table" or "thead" or "tbody" or "tr")
                {
                    if (!string.IsNullOrWhiteSpace(text.Value)) throw new ArgumentException($"{audience} text needs a paragraph, heading or cell.");
                    return;
                }
                if (container is "br" or "hr") throw new ArgumentException("Use empty br and hr tags.");
                var expanded = Expand(text.Value, visible);
                if (visible) parent.Add(new XText(expanded));
                return;
            }

            var element = (XElement)node;
            var tag = element.Name.LocalName;
            if (!Allowed(container, tag))
                throw new ArgumentException($"{audience} report has an unsupported element inside {container}. Choose a block from the toolbar.");
            var output = new XElement(tag);
            foreach (var attribute in element.Attributes())
            {
                switch (attribute.Name.LocalName)
                {
                    case "data-if":
                        var hasValue = Resolve(attribute.Value).Value is not null;
                        visible &= hasValue;
                        break;
                    case "colspan" when tag is "td" or "th" && attribute.Value is "1" or "2" or "3" or "4":
                        output.Add(new XAttribute("colspan", attribute.Value));
                        break;
                    case "data-history" when tag == "table" && !element.Nodes().Any():
                        break;
                    default:
                        throw new ArgumentException($"{audience} report has an unsupported attribute on {tag}.");
                }
            }

            if (element.Attribute("data-history") is { } limit)
            {
                if (++_history > 1 || !bindings.ContainsKey("alert.sensorType") ||
                    !int.TryParse(limit.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var rows) ||
                    rows is < 1 or > 10)
                    throw new ArgumentException("Choose one synthetic sensor history table with a limit of 1 to 10 rows.");
                if (visible && readings is { Count: > 0 }) parent.Add(History(readings, rows));
                else if (visible) diagnostics.Add($"{audience} · No recent readings captured.");
                return;
            }
            foreach (var child in element.Nodes())
                Write(output, child, visible);
            if (!visible) return;
            if (output.IsEmpty && tag is not ("br" or "hr")) output.Value = "";
            parent.Add(output);
        }

        private Binding Resolve(string path)
        {
            if (++_tokens > 128) throw new ArgumentException("Use at most 128 bindings per audience.");
            if (path.Length is 0 or > 80 || !path.All(c => char.IsAsciiLetterOrDigit(c) || c == '.'))
                throw new ArgumentException($"{audience} field syntax is invalid. Insert a field from Source data.");
            if (!bindings.TryGetValue(path, out var field))
                throw new ArgumentException($"{audience} field {path} is unavailable for this source.");
            if (!staff && field.Field.StaffOnly)
                throw new ArgumentException($"{field.Field.Name} is staff only. Remove it from the {audience.ToLowerInvariant()} view.");
            return field;
        }

        public string Expand(string text, bool visible)
        {
            var result = new StringBuilder();
            var offset = 0;
            while (offset < text.Length)
            {
                var start = text.AsSpan(offset).IndexOfAny('{', '}');
                if (start < 0) { result.Append(text, offset, text.Length - offset); break; }
                result.Append(text, offset, start);
                start += offset;
                var end = text.IndexOf("}}", start, StringComparison.Ordinal);
                if (end < start + 3 || !text.AsSpan(start).StartsWith("{{", StringComparison.Ordinal))
                    throw new ArgumentException($"{audience} has an unfinished field. Insert one from Source data.");
                var token = text[(start + 2)..end].Split('|', 2);
                var field = Resolve(token[0]);
                var format = token.Length == 2 ? token[1] : null;
                if (format is not null && !field.Field.Formats.Contains(format, StringComparer.Ordinal))
                    throw new ArgumentException($"Choose a supported format for {field.Field.Name}.");
                if (visible && field.Value is null) diagnostics.Add($"{audience} · {field.Field.Name} unavailable.");
                if (visible) result.Append(Format(field.Value, format) ?? "Unavailable");
                offset = end + 2;
            }
            if ((_characters += result.Length) > MaxFragment)
                throw new ArgumentException($"{audience} output exceeds the text limit.");
            return result.ToString();
        }

        private static bool Allowed(string parent, string tag) => parent switch
        {
            "report" => tag is "h2" or "h3" or "p" or "table" or "hr",
            "p" or "h2" or "h3" or "td" or "th" or "strong" or "em" => tag is "strong" or "em" or "br",
            "table" => tag is "thead" or "tbody" or "tr",
            "thead" or "tbody" => tag == "tr",
            "tr" => tag is "th" or "td",
            _ => false
        };
    }
}
