using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace Orient.Admin.Infrastructure;

public static class HtmlHelpers
{
    public static readonly JsonSerializerOptions JsonWeb = new(JsonSerializerDefaults.Web);

    /// <summary>&lt;option&gt; list with optional empty first entry.</summary>
    public static IHtmlContent Options(this IHtmlHelper html, IEnumerable<SelectItem> items, object? selected, string? emptyText = "— All —")
    {
        var sel = selected?.ToString();
        var b = new HtmlContentBuilder();
        if (emptyText is not null) b.AppendHtml($"<option value=\"\">{HtmlEncoder.Default.Encode(emptyText)}</option>");
        foreach (var i in items)
        {
            var s = string.Equals(i.Value, sel, StringComparison.Ordinal) ? " selected" : "";
            b.AppendHtml($"<option value=\"{HtmlEncoder.Default.Encode(i.Value)}\"{s}>{HtmlEncoder.Default.Encode(i.Text)}</option>");
        }
        return b;
    }

    /// <summary>
    /// Embeds data for page scripts as a non-executable JSON block (CSP forbids inline scripts; JSON blocks are not executed).
    /// "&lt;" is escaped so the payload can never close the element.
    /// </summary>
    public static IHtmlContent JsonData(this IHtmlHelper html, string id, object? data)
    {
        var json = JsonSerializer.Serialize(data, JsonWeb).Replace("<", "\\u003c").Replace(">", "\\u003e").Replace("&", "\\u0026");
        return new HtmlString($"<script type=\"application/json\" id=\"{HtmlEncoder.Default.Encode(id)}\">{json}</script>");
    }

    /// <summary>data-* attributes consumed by map-common.js (tile server is configurable: Map:TileUrl etc.).</summary>
    public static IHtmlContent MapAttributes(this IHtmlHelper html, MapOptions m)
    {
        string E(string s) => HtmlEncoder.Default.Encode(s);
        return new HtmlString($"data-tile-url=\"{E(m.TileUrl)}\" data-attribution=\"{E(m.Attribution)}\" data-max-zoom=\"{m.MaxZoom}\" " +
                              $"data-lat=\"{Inv.D(m.DefaultLatitude)}\" data-lon=\"{Inv.D(m.DefaultLongitude)}\" data-zoom=\"{m.DefaultZoom}\"");
    }

    public static IHtmlContent Badge(string text, string css) =>
        new HtmlString($"<span class=\"badge {css}\">{HtmlEncoder.Default.Encode(text)}</span>");

    public static IHtmlContent YesNo(bool? v) => v switch
    {
        true => new HtmlString("<i class=\"bi bi-check-circle-fill text-success\" title=\"Yes\"></i>"),
        false => new HtmlString("<i class=\"bi bi-x-circle-fill text-danger\" title=\"No\"></i>"),
        _ => new HtmlString("<span class=\"text-body-secondary\">—</span>")
    };
}
