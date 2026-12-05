using Microsoft.AspNetCore.Html;

namespace HostControl.Hub.Pages;

/// <summary>
/// Small line icons for buttons (24×24 grid, drawn with the text colour). Usage in a view:
/// <c>&lt;button class="btn"&gt;@Icon.Svg("refresh")Neu laden&lt;/button&gt;</c>.
/// </summary>
public static class Icon
{
    private static readonly Dictionary<string, string> Paths = new(StringComparer.Ordinal)
    {
        ["activity"] = "<path d=\"M22 12h-4l-3 9L9 3l-3 9H2\"/>",
        ["settings"] = "<path d=\"M4 6h10M18 6h2M4 12h4M12 12h8M4 18h12M20 18h0\"/><circle cx=\"16\" cy=\"6\" r=\"2\"/><circle cx=\"10\" cy=\"12\" r=\"2\"/><circle cx=\"18\" cy=\"18\" r=\"2\"/>",
        ["list"] = "<path d=\"M8 6h13M8 12h13M8 18h13M3.5 6h.01M3.5 12h.01M3.5 18h.01\"/>",
        ["pulse"] = "<path d=\"M19.5 12.6 12 20l-7.5-7.4A5 5 0 1 1 12 6a5 5 0 1 1 7.5 6.6z\"/><path d=\"M4 12h4l2-3 3 6 2-3h5\"/>",
        ["refresh"] = "<path d=\"M21 12a9 9 0 1 1-2.64-6.36L21 8\"/><path d=\"M21 3v5h-5\"/>",
        ["restore"] = "<path d=\"M3 12a9 9 0 1 0 2.64-6.36L3 8\"/><path d=\"M3 3v5h5\"/>",
        ["download"] = "<path d=\"M12 3v12M7 10l5 5 5-5M5 21h14\"/>",
        ["copy"] = "<rect x=\"9\" y=\"9\" width=\"11\" height=\"11\" rx=\"2\"/><path d=\"M5 15V5a1 1 0 0 1 1-1h10\"/>",
        ["share"] = "<circle cx=\"18\" cy=\"5\" r=\"3\"/><circle cx=\"6\" cy=\"12\" r=\"3\"/><circle cx=\"18\" cy=\"19\" r=\"3\"/><path d=\"M8.6 13.5l6.8 4M15.4 6.5l-6.8 4\"/>",
        ["globe"] = "<circle cx=\"12\" cy=\"12\" r=\"9\"/><path d=\"M3 12h18M12 3a14 14 0 0 1 0 18M12 3a14 14 0 0 0 0 18\"/>",
        ["terminal"] = "<path d=\"M4 17l6-6-6-6M12 19h8\"/>",
        ["shield"] = "<path d=\"M12 3l8 3v6c0 5-3.5 8-8 9-4.5-1-8-4-8-9V6z\"/>",
        ["shield-off"] = "<path d=\"M12 3l8 3v6c0 1.6-.4 3-1 4.2M5.5 5.6 4 6v6c0 5 3.5 8 8 9 2-.5 3.8-1.4 5.1-2.8M3 3l18 18\"/>",
        ["trash"] = "<path d=\"M3 6h18M8 6V4h8v2M6 6l1 14h10l1-14\"/>",
        ["pencil"] = "<path d=\"M12 20h9M16.5 3.5a2.1 2.1 0 0 1 3 3L7 19l-4 1 1-4z\"/>",
        ["check"] = "<path d=\"M5 12.5l4.5 4.5L19 7\"/>",
        ["mail"] = "<rect x=\"3\" y=\"5\" width=\"18\" height=\"14\" rx=\"2\"/><path d=\"M3 7l9 6 9-6\"/>",
        ["import"] = "<path d=\"M12 3v12M7 10l5 5 5-5\"/><path d=\"M4 15v4a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2v-4\"/>",
        ["power"] = "<path d=\"M12 2v10\"/><path d=\"M18.4 6.6a9 9 0 1 1-12.8 0\"/>",
        ["play"] = "<path d=\"M7 4l13 8-13 8z\"/>",
        ["stop"] = "<rect x=\"6\" y=\"6\" width=\"12\" height=\"12\" rx=\"1.5\"/>",
        ["database"] = "<ellipse cx=\"12\" cy=\"5\" rx=\"8\" ry=\"3\"/><path d=\"M4 5v6c0 1.7 3.6 3 8 3s8-1.3 8-3V5M4 11v6c0 1.7 3.6 3 8 3s8-1.3 8-3v-6\"/>",
        ["logout"] = "<path d=\"M9 21H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h4M16 17l5-5-5-5M21 12H9\"/>",
        ["key"] = "<circle cx=\"7.5\" cy=\"15.5\" r=\"4.5\"/><path d=\"M10.7 12.3 21 2M17 6l3 3M14 9l2 2\"/>",
        ["plus"] = "<path d=\"M12 5v14M5 12h14\"/>",
        ["hash"] = "<path d=\"M4 9h16M4 15h16M10 3 8 21M16 3l-2 18\"/>",
        ["arrow-right"] = "<path d=\"M5 12h14M13 6l6 6-6 6\"/>",
        ["home"] = "<path d=\"M3 11l9-8 9 8M5 9.5V21h14V9.5\"/>",
        ["fingerprint"] = "<path d=\"M12 11v3c0 2.5-.7 4.8-2 6.7M8 14a4 4 0 0 1 8 0v1M7.2 7.5A7 7 0 0 1 19 12v2c0 1.4-.2 2.7-.5 4M5 12a7 7 0 0 1 .4-2.4M16 19.5c.4-.9.6-1.9.8-3\"/>",
        ["ban"] = "<circle cx=\"12\" cy=\"12\" r=\"9\"/><path d=\"M5.7 5.7l12.6 12.6\"/>",
        ["user"] = "<circle cx=\"12\" cy=\"8\" r=\"4\"/><path d=\"M4 21a8 8 0 0 1 16 0\"/>",
        ["unfold"] = "<path d=\"M7 15l5 5 5-5M7 9l5-5 5 5\"/>",
        ["fold"] = "<path d=\"M7 20l5-5 5 5M7 4l5 5 5-5\"/>",
        ["server"] = "<rect x=\"3\" y=\"4\" width=\"18\" height=\"7\" rx=\"2\"/><rect x=\"3\" y=\"13\" width=\"18\" height=\"7\" rx=\"2\"/><path d=\"M7 7.5h.01M7 16.5h.01\"/>",
    };

    public static IHtmlContent Svg(string name, int size = 16) =>
        !Paths.TryGetValue(name, out var path) ? throw new ArgumentException($"unknown icon '{name}' (see Icon.Paths)", nameof(name)) :
        new HtmlString($"<svg class=\"ic\" width=\"{size}\" height=\"{size}\" viewBox=\"0 0 24 24\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"2\" " +
                       $"stroke-linecap=\"round\" stroke-linejoin=\"round\" aria-hidden=\"true\">{path}</svg>");
}
