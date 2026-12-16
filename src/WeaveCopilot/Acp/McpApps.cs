using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GitHub.Copilot;

namespace WeaveCopilot.Acp;

/// <summary>
/// MCP App views (SEP-1865): the shapes Fleet gets for a tool's <c>ui://</c> view, and the ask before a view calls a tool.
/// Resources keep MCP's own shape (<c>uri, mimeType, text | blob, _meta.ui</c>) so a client can treat them like any MCP resource.
/// </summary>
public static class McpApps
{
    /// <summary>A view bigger than this (text bytes in UTF-8, or base64 characters) is left out of the update; the client can read it with <c>_fleet/mcp_app/read</c>.</summary>
    public const int MaxBytes = 1024 * 1024;

    /// <summary>An MCP resource content entry, without the null fields.</summary>
    public static JsonObject Content(string? uri, string? mimeType, string? text, string? blob, JsonObject? meta)
    {
        var o = new JsonObject { ["uri"] = uri, ["mimeType"] = mimeType };
        if (text is not null) o["text"] = text;
        if (blob is not null) o["blob"] = blob;
        if (meta is { Count: > 0 }) o["_meta"] = meta;
        return o;
    }

    /// <summary>
    /// The <c>_meta.uiResource</c> of a finished tool call: its view, with the MCP server and tool that made it. Over
    /// <see cref="MaxBytes"/> the text/blob is dropped and <c>omitted: "tooLarge"</c> plus <c>size</c> say why.
    /// </summary>
    public static JsonObject UiResource(ToolExecutionCompleteUIResource r, string? server, string? tool)
    {
        var size = r.Text is { } t ? Encoding.UTF8.GetByteCount(t) : r.Blob?.Length ?? 0;
        var tooLarge = size > MaxBytes;
        var o = Content(r.Uri, r.MimeType, tooLarge ? null : r.Text, tooLarge ? null : r.Blob, UiMeta(r.Meta?.Ui));
        o["server"] = server;
        o["tool"] = tool;
        if (tooLarge) { o["omitted"] = "tooLarge"; o["size"] = size; }
        return o;
    }

    /// <summary>
    /// The tool's MCP <c>CallToolResult</c> for its view (<c>ui/notifications/tool-result</c>): <c>{content, structuredContent?}</c>, the
    /// blocks and JSON as the CLI recorded them (read from the event's own JSON so nothing is re-shaped). No <c>_meta</c>: the CLI keeps
    /// only a FIDES label (<c>mcpMeta: {ifc}</c>) of it, not the server's. Over <see cref="MaxBytes"/>: <c>{omitted: "tooLarge", size}</c>.
    /// </summary>
    public static JsonObject Result(SessionEvent ev)
    {
        var raw = Json.Parse(ev.ToJson())?["data"]?["result"];
        var content = raw?["contents"]?.DeepClone() as JsonArray;
        if (content is null)
        {
            content = [];
            if (raw.Str("content") is { Length: > 0 } text) content.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        }
        var o = new JsonObject { ["content"] = content };
        if (raw?["structuredContent"] is { } structured) o["structuredContent"] = structured.DeepClone();
        var size = Encoding.UTF8.GetByteCount(o.ToJsonString());
        return size > MaxBytes ? new JsonObject { ["omitted"] = "tooLarge", ["size"] = size } : o;
    }

    /// <summary>The resource's <c>_meta</c> as MCP writes it: <c>{ui: {csp: {connectDomains, resourceDomains, frameDomains, baseUriDomains}, permissions: {camera: {}, ...}, domain, prefersBorder}}</c>.</summary>
    private static JsonObject? UiMeta(ToolExecutionCompleteUIResourceMetaUI? ui)
    {
        if (ui is null) return null;
        var o = new JsonObject();
        if (ui.Csp is { } c)
        {
            var csp = new JsonObject();
            void Add(string key, string[]? domains) { if (domains is not null) csp[key] = new JsonArray(domains.Select(d => (JsonNode?)d).ToArray()); }
            Add("connectDomains", c.ConnectDomains);
            Add("resourceDomains", c.ResourceDomains);
            Add("frameDomains", c.FrameDomains);
            Add("baseUriDomains", c.BaseUriDomains);
            o["csp"] = csp;
        }
        if (ui.Permissions is { } p)
        {
            var asked = new JsonObject();
            if (p.Camera is not null) asked["camera"] = new JsonObject();
            if (p.Microphone is not null) asked["microphone"] = new JsonObject();
            if (p.Geolocation is not null) asked["geolocation"] = new JsonObject();
            if (p.ClipboardWrite is not null) asked["clipboardWrite"] = new JsonObject();
            o["permissions"] = asked;
        }
        if (ui.Domain is not null) o["domain"] = ui.Domain;
        if (ui.PrefersBorder is { } border) o["prefersBorder"] = border;
        return new JsonObject { ["ui"] = o };
    }

    private static long _calls;

    /// <summary>The <c>session/request_permission</c> tool call for a view's tool call, shaped like an MCP tool's ask.</summary>
    public static JsonObject PermissionToolCall(string server, string tool, JsonObject? arguments) => new()
    {
        ["toolCallId"] = "app-call-" + Interlocked.Increment(ref _calls),
        ["title"] = $"{server} view wants to call {tool}",
        ["kind"] = "other",
        ["status"] = "pending",
        ["rawInput"] = arguments?.DeepClone() ?? new JsonObject(),
        ["_meta"] = new JsonObject { ["toolName"] = tool, ["mcpApp"] = new JsonObject { ["server"] = server, ["tool"] = tool } },
    };

    public static JsonObject? ToObject(IDictionary<string, JsonElement>? map)
    {
        if (map is null) return null;
        var o = new JsonObject();
        foreach (var (k, v) in map) o[k] = Json.FromElement(v);
        return o;
    }

    public static Dictionary<string, JsonElement>? ToElements(JsonObject? o)
    {
        if (o is null) return null;
        using var doc = JsonDocument.Parse(o.ToJsonString());
        return doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
    }
}
