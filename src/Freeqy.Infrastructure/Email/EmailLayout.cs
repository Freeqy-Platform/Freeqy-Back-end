using System.Net;
using System.Text;

namespace Freeqy.Infrastructure.Email;

/// <summary>A rendered email: the same content as HTML and as plain text.</summary>
public sealed record EmailContent(string Subject, string Html, string Text);

/// <summary>
/// Builds an email on the shared Freeqy layout (text logo header, content block, button, footer) and its plain-text
/// version at the same time. Every value passed in is plain text and is HTML-encoded here, so user-provided names and
/// reasons are safe.
/// </summary>
public sealed class EmailBuilder
{
    private const string Brand = "Freeqy";
    private const string AccentColor = "#3b82f6";

    private readonly string _heading;
    private readonly StringBuilder _html = new();
    private readonly StringBuilder _text = new();
    private string? _preheader;

    public EmailBuilder(string heading)
    {
        _heading = heading;
    }

    /// <summary>The short preview line mail clients show next to the subject.</summary>
    public EmailBuilder Preheader(string text)
    {
        _preheader = text;
        return this;
    }

    public EmailBuilder Paragraph(string text)
    {
        _html.Append("<p style=\"margin:0 0 16px;font-size:16px;line-height:1.5;color:#4b5563;\">")
            .Append(Encode(text))
            .Append("</p>");
        _text.AppendLine(text).AppendLine();
        return this;
    }

    /// <summary>A call-to-action button; the plain-text version shows the label and the full link.</summary>
    public EmailBuilder Button(string label, string url)
    {
        _html.Append("<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"0\" style=\"margin:8px auto 24px;\"><tr>")
            .Append("<td style=\"border-radius:6px;background-color:").Append(AccentColor).Append(";\">")
            .Append("<a href=\"").Append(Encode(url)).Append("\" target=\"_blank\" ")
            .Append("style=\"display:inline-block;padding:12px 24px;font-size:16px;font-weight:600;color:#ffffff;text-decoration:none;border-radius:6px;\">")
            .Append(Encode(label))
            .Append("</a></td></tr></table>")
            .Append("<p style=\"margin:0 0 16px;font-size:13px;line-height:1.5;color:#6b7280;word-break:break-all;\">")
            .Append("If the button doesn't work, copy this link into your browser: ")
            .Append("<a href=\"").Append(Encode(url)).Append("\" style=\"color:").Append(AccentColor).Append(";\">")
            .Append(Encode(url)).Append("</a></p>");
        _text.Append(label).AppendLine(":").AppendLine(url).AppendLine();
        return this;
    }

    /// <summary>A one-time code, shown large and easy to copy.</summary>
    public EmailBuilder Code(string code)
    {
        _html.Append("<p style=\"margin:8px 0 24px;text-align:center;\">")
            .Append("<span style=\"display:inline-block;padding:12px 24px;font-size:28px;font-weight:700;letter-spacing:6px;")
            .Append("font-family:Consolas,Menlo,monospace;color:#1f2a44;background-color:#f1f5f9;border-radius:6px;\">")
            .Append(Encode(code))
            .Append("</span></p>");
        _text.AppendLine(code).AppendLine();
        return this;
    }

    /// <summary>A quoted block, e.g. a reason written by an admin.</summary>
    public EmailBuilder Quote(string text)
    {
        _html.Append("<p style=\"margin:0 0 16px;padding:12px 16px;font-size:15px;line-height:1.5;color:#1f2a44;")
            .Append("background-color:#f8fafc;border-left:4px solid ").Append(AccentColor).Append(";white-space:pre-line;\">")
            .Append(Encode(text))
            .Append("</p>");
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
            _text.Append("> ").AppendLine(line);
        _text.AppendLine();
        return this;
    }

    public EmailContent Build(string subject) => new(subject, BuildHtml(subject), BuildText());

    private string BuildHtml(string subject)
    {
        var html = new StringBuilder();
        html.Append("<!DOCTYPE html><html lang=\"en\"><head>")
            .Append("<meta http-equiv=\"Content-Type\" content=\"text/html; charset=UTF-8\" />")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1.0\" />")
            .Append("<meta name=\"x-apple-disable-message-reformatting\" />")
            .Append("<title>").Append(Encode(subject)).Append("</title>")
            .Append("</head>")
            .Append("<body style=\"margin:0;padding:0;width:100%;background-color:#f8fafc;font-family:Helvetica,Arial,sans-serif;color:#1f2a44;\">");

        if (!string.IsNullOrWhiteSpace(_preheader))
        {
            html.Append("<div style=\"display:none;max-height:0;max-width:0;overflow:hidden;opacity:0;font-size:1px;line-height:1px;\">")
                .Append(Encode(_preheader))
                .Append("</div>");
        }

        html.Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"background-color:#f8fafc;\">")
            .Append("<tr><td align=\"center\" style=\"padding:32px 16px;\">")
            .Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"max-width:600px;\">")
            // Header: text logo
            .Append("<tr><td align=\"center\" style=\"padding:0 0 24px;\">")
            .Append("<span style=\"font-size:28px;font-weight:700;letter-spacing:-0.5px;color:").Append(AccentColor).Append(";\">")
            .Append(Brand).Append("</span></td></tr>")
            // Content
            .Append("<tr><td style=\"padding:40px;background-color:#ffffff;border-radius:8px;\">")
            .Append("<h1 style=\"margin:0 0 20px;font-size:22px;font-weight:700;color:#1f2a44;\">")
            .Append(Encode(_heading)).Append("</h1>")
            .Append(_html)
            .Append("<p style=\"margin:24px 0 0;font-size:16px;line-height:1.5;color:#4b5563;\">The Freeqy team</p>")
            .Append("</td></tr>")
            // Footer
            .Append("<tr><td align=\"center\" style=\"padding:24px 16px 0;font-size:12px;line-height:1.5;color:#9ca3af;\">")
            .Append(Encode(FooterNote))
            .Append("<br />&copy; ").Append(Brand)
            .Append("</td></tr>")
            .Append("</table></td></tr></table></body></html>");

        return html.ToString();
    }

    private string BuildText()
    {
        var text = new StringBuilder();
        text.AppendLine(Brand).AppendLine()
            .AppendLine(_heading).AppendLine()
            .Append(_text)
            .AppendLine("The Freeqy team").AppendLine()
            .AppendLine("--")
            .AppendLine(FooterNote);
        return text.ToString();
    }

    private const string FooterNote =
        "You're receiving this email because of activity on your Freeqy account. It's an account email, so it's sent even if you turned notifications off.";

    private static string Encode(string value) => WebUtility.HtmlEncode(value);
}
