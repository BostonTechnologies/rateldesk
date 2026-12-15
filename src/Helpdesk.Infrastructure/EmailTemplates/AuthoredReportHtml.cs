using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AutomationTrace;
using AutomationTrace.Contracts;

namespace Helpdesk.Infrastructure.EmailTemplates;

/// <summary>
/// Decode once and re-emit only a small, inert XML-compatible HTML vocabulary.
/// Never hand the caller's bytes, URL choices or CSS to an HTML renderer.
/// </summary>
public static partial class AuthoredReportHtml
{
    public static bool TrySanitize(string? html, string? fallback, out string sanitized)
    {
        sanitized = "";
        if (!AutomationTraceValidation.Text(html, AuthoredIncidentContract.MaximumHtml, multiline: true) ||
            !AutomationTraceValidation.Text(fallback, AuthoredIncidentContract.MaximumText, multiline: true) ||
            Encoding.UTF8.GetByteCount(html!) > AuthoredIncidentContract.MaximumHtml)
            return false;

        XElement root;
        try
        {
            using var source = new StringReader("<report>" + html + "</report>");
            using var reader = XmlReader.Create(source, new XmlReaderSettings
            {
                XmlResolver = null, DtdProcessing = DtdProcessing.Prohibit,
                MaxCharactersInDocument = AuthoredIncidentContract.MaximumHtml + 32
            });
            root = XElement.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException) { return false; }

        var elements = 0;
        foreach (var node in root.DescendantNodes())
        {
            var parent = node.Parent!.Name.LocalName;
            if (node is XElement element)
            {
                if (++elements > AuthoredIncidentContract.MaximumElements ||
                    element.Ancestors().Take(AuthoredIncidentContract.MaximumDepth + 1).Count() > AuthoredIncidentContract.MaximumDepth ||
                    !Allowed(parent, element)) return false;
            }
            else if (node is not XText text || node is XCData ||
                parent is "report" or "table" or "thead" or "tbody" or "tr" && !string.IsNullOrWhiteSpace(text.Value))
                return false;
        }

        var plain = FoldWhitespace(string.Join(' ', root.DescendantNodes().OfType<XText>().Select(t => t.Value)));
        // Check both text boundaries and adjacent inline fragments (split secrets, domains, etc.).
        var blocks = root.Descendants().Where(element => element.Name.LocalName is "p" or "h2" or "h3" or "th" or "td");
        if (plain != FoldWhitespace(fallback!) || !SafeText(plain) || !SafeText(FoldWhitespace(string.Join(' ', blocks.Select(block => block.Value)))))
            return false;
        sanitized = string.Concat(root.Elements().Select(element => element.ToString(SaveOptions.DisableFormatting)));
        return Encoding.UTF8.GetByteCount(sanitized) <= AuthoredIncidentContract.MaximumHtml;
    }

    private static bool Allowed(string parent, XElement element)
    {
        var tag = element.Name.LocalName;
        if (element.Name.Namespace != XNamespace.None ||
            element.Attributes().Any(a => tag is not ("th" or "td") || a.Name != "colspan" || a.Value is not ("1" or "2" or "3" or "4")) ||
            (tag is "br" or "hr" ? !element.IsEmpty : element.IsEmpty)) return false;
        return parent switch
        {
            "report" => tag is "h2" or "h3" or "p" or "table" or "hr",
            "h2" or "h3" or "p" or "td" or "th" or "strong" or "em" => tag is "strong" or "em" or "br",
            "table" => tag is "thead" or "tbody" or "tr",
            "thead" or "tbody" => tag == "tr",
            "tr" => tag is "th" or "td",
            _ => false
        };
    }

    private static string FoldWhitespace(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static bool SafeText(string value) => !SensitiveText().IsMatch(value) &&
        !value.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n'));

    [GeneratedRegex(@"(?i)://|www\.|\b(?:password|passwd|pwd|credential|secret|token|authorization|api[_ -]?key|cookie|client_secret|app_password|access_token|refresh_token)\s*[:=]|\b(?:host|username|user\s+id|database)\s*=|\bbearer\s+\S+|\b(?:\d{1,3}\.){3}\d{1,3}\b|(?:\b[\w-]+\.)+[a-z]{2,}\b|(?:javascript|data|mailto|file):\S|</?[a-z][^>]*>|\{\{|\}\}",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveText();
}
