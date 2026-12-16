using System.Text.Json.Nodes;
using WeaveCopilot.Acp;
using Xunit;

namespace WeaveCopilot.Tests;

/// <summary>MCP App views: the opt-in, the view on a finished tool call, and a view's own reads and tool calls. All content is invented.</summary>
public class McpAppTests
{
    private static (Wire wire, FakeHost host) Start()
    {
        var wire = new Wire();
        var host = new FakeHost();
        new AcpAgent(wire.Rpc, host, false, "0.1.0", _ => { }).Attach();
        return (wire, host);
    }

    private static JsonObject Obj(params (string, JsonNode?)[] kv) { var o = new JsonObject(); foreach (var (k, v) in kv) o[k] = v; return o; }

    private static JsonObject OptIn() => Obj(("protocolVersion", 1), ("clientCapabilities", Obj(("_meta", Obj(("mcpApps", true))))));

    private static GitHub.Copilot.SessionEvent McpStart(string id) => Ev.Make("tool.execution_start",
        $$$"""{"toolCallId":"{{{id}}}","toolName":"harbor-show_metrics","mcpServerName":"harbor","mcpToolName":"show_metrics","arguments":{}}""");

    private static GitHub.Copilot.SessionEvent DoneWithView(string id, string html, string result = "") => Ev.Make("tool.execution_complete",
        """{"toolCallId":"ID","success":true,"result":{"content":"chart drawn"RESULT,"uiResource":{"uri":"ui://harbor/chart.html","mimeType":"text/html;profile=mcp-app","text":"HTML","_meta":{"ui":{"csp":{"connectDomains":["https://api.example.test"],"resourceDomains":["https://cdn.example.test"]},"permissions":{"clipboardWrite":{}},"prefersBorder":true}}}}}"""
            .Replace("\"ID\"", $"\"{id}\"").Replace("\"HTML\"", $"\"{html}\"").Replace("RESULT", result));

    [Fact]
    public async Task Without_the_opt_in_nothing_changes()
    {
        var (wire, host) = Start();
        var init = await wire.ResultAsync("initialize", Obj(("protocolVersion", 1)));
        Assert.False(host.StartedWithApps);
        Assert.Null(init["_meta"]!["mcpApps"]);
        var res = await wire.ResultAsync("session/new", Obj(("cwd", "/w")));
        Assert.Null(res["_meta"]);
        var load = await wire.ResultAsync("session/load", Obj(("sessionId", "s-1"), ("cwd", "/w")));
        Assert.Null(load["_meta"]);
        var err = (await wire.CallAsync("_fleet/mcp_app/read", Obj(("sessionId", "s-1"), ("server", "harbor"), ("uri", "ui://harbor/chart.html"))))["error"]!;
        Assert.Equal("MCP App views are off for this session", err.Str("message"));
        Assert.Empty(host.Session.AppReads);
        await wire.CloseAsync();
    }

    [Fact]
    public async Task The_opt_in_starts_the_cli_with_views_and_each_session_says_whether_it_got_them()
    {
        var (wire, host) = Start();
        var init = await wire.ResultAsync("initialize", OptIn());
        Assert.True(host.StartedWithApps);
        Assert.True(init["_meta"]!["mcpApps"]!.GetValue<bool>());

        var refused = await wire.ResultAsync("session/new", Obj(("cwd", "/w")));
        Assert.False(refused["_meta"]!["mcpApps"]!.GetValue<bool>());
        host.Session.McpApps = true;
        var load = await wire.ResultAsync("session/load", Obj(("sessionId", "s-1"), ("cwd", "/w")));
        Assert.True(load["_meta"]!["mcpApps"]!.GetValue<bool>());
        await wire.CloseAsync();
    }

    [Fact]
    public void A_finished_mcp_call_carries_its_view_with_server_tool_and_csp_in_meta()
    {
        var m = new EventMapper();
        var outs = new[] { McpStart("t1"), DoneWithView("t1", "<h1>Harbor</h1>") }.SelectMany(m.Map).Cast<Update>().ToList();
        var update = outs[1].Body;
        Assert.Equal("tool_call_update", update.Str("sessionUpdate"));
        Assert.Equal("chart drawn", update["content"]![0]!["content"]!.Str("text"));
        var ui = update["_meta"]!["uiResource"]!;
        Assert.Equal("ui://harbor/chart.html", ui.Str("uri"));
        Assert.Equal("text/html;profile=mcp-app", ui.Str("mimeType"));
        Assert.Equal("<h1>Harbor</h1>", ui.Str("text"));
        Assert.Equal("harbor", ui.Str("server"));
        Assert.Equal("show_metrics", ui.Str("tool"));
        Assert.Equal("https://api.example.test", ui["_meta"]!["ui"]!["csp"]!["connectDomains"]![0]!.GetValue<string>());
        Assert.Equal("https://cdn.example.test", ui["_meta"]!["ui"]!["csp"]!["resourceDomains"]![0]!.GetValue<string>());
        Assert.NotNull(ui["_meta"]!["ui"]!["permissions"]!["clipboardWrite"]);
        Assert.Null(ui["_meta"]!["ui"]!["permissions"]!["camera"]);
        Assert.True(ui["_meta"]!["ui"]!["prefersBorder"]!.GetValue<bool>());
        Assert.Null(ui["omitted"]);
    }

    [Fact]
    public void A_view_over_one_megabyte_is_left_out_with_a_marker_and_its_size()
    {
        var html = new string('x', McpApps.MaxBytes + 1);
        var ui = new[] { McpStart("t1"), DoneWithView("t1", html) }.SelectMany(new EventMapper().Map).Cast<Update>().Last().Body["_meta"]!["uiResource"]!;
        Assert.Null(ui["text"]);
        Assert.Equal("tooLarge", ui.Str("omitted"));
        Assert.Equal(McpApps.MaxBytes + 1, ui["size"]!.GetValue<int>());
        Assert.Equal("ui://harbor/chart.html", ui.Str("uri"));
        Assert.Equal("harbor", ui.Str("server"));
    }

    private static JsonNode WireMeta(string result)
    {
        var update = new[] { McpStart("t1"), DoneWithView("t1", "<p/>", result) }.SelectMany(new EventMapper().Map).Cast<Update>().Last().Body;
        return Json.Parse(Json.Serialize(update))!["_meta"]!;
    }

    [Fact]
    public void A_view_gets_the_tools_mcp_blocks_and_structured_content_as_the_cli_recorded_them()
    {
        var meta = WireMeta(""","contents":[{"type":"text","text":"3 points"},{"type":"image","data":"aGk=","mimeType":"image/png"}],"structuredContent":{"series":[1,2,3],"unit":null}""");
        var result = meta["mcpResult"]!;
        Assert.Equal("3 points", result["content"]![0]!.Str("text"));
        Assert.Equal("image/png", result["content"]![1]!.Str("mimeType"));
        Assert.Equal(3, result["structuredContent"]!["series"]!.AsArray().Count);
        Assert.True(result["structuredContent"]!.AsObject().ContainsKey("unit"));   // a null in the data stays on the wire
        Assert.Null(result["_meta"]);                                               // the CLI doesn't keep the server's _meta
        Assert.NotNull(meta["uiResource"]);
    }

    [Fact]
    public void Without_blocks_the_result_is_the_text_and_without_structured_content_there_is_none()
    {
        var result = WireMeta("")["mcpResult"]!;
        Assert.Equal("chart drawn", Assert.Single(result["content"]!.AsArray())!.Str("text"));
        Assert.Null(result["structuredContent"]);
    }

    [Fact]
    public void A_result_over_one_megabyte_is_left_out_with_a_marker()
    {
        var result = WireMeta($$""","structuredContent":{"blob":"{{new string('y', McpApps.MaxBytes)}}"}""")["mcpResult"]!;
        Assert.Equal("tooLarge", result.Str("omitted"));
        Assert.True(result["size"]!.GetValue<int>() > McpApps.MaxBytes);
        Assert.Null(result["content"]);
    }

    [Fact]
    public void A_tool_without_a_view_has_no_ui_meta()
    {
        var outs = new[] { Ev.ToolStart("t1", "bash", "{}"), Ev.ToolDone("t1", true, "ok") }.SelectMany(new EventMapper().Map).Cast<Update>().ToList();
        Assert.Null(outs[1].Body["_meta"]);
    }

    [Fact]
    public async Task A_view_reads_its_resource_from_the_session()
    {
        var (wire, host) = Start();
        host.Session.McpApps = true;
        await wire.ResultAsync("initialize", OptIn());
        await wire.ResultAsync("session/new", Obj(("cwd", "/w")));
        var res = await wire.ResultAsync("_fleet/mcp_app/read", Obj(("sessionId", "s-1"), ("server", "harbor"), ("uri", "ui://harbor/chart.html")));
        Assert.Equal(("harbor", "ui://harbor/chart.html"), Assert.Single(host.Session.AppReads));
        Assert.Equal("<p>chart</p>", res["contents"]![0]!.Str("text"));
        await wire.CloseAsync();
    }

    [Theory]
    [InlineData("reject_once")]
    [InlineData(null)]
    public async Task A_view_calling_a_tool_is_asked_first_and_a_denial_calls_nothing(string? choice)
    {
        var (wire, host) = Start();
        host.Session.McpApps = true;
        await wire.ResultAsync("initialize", OptIn());
        await wire.ResultAsync("session/new", Obj(("cwd", "/w")));
        JsonObject? asked = null;
        wire.OnAgentRequest = m =>
        {
            asked = m["params"]!.AsObject();
            return Obj(("outcome", choice is null ? Obj(("outcome", "cancelled")) : Obj(("outcome", "selected"), ("optionId", choice))));
        };
        var err = (await wire.CallAsync("_fleet/mcp_app/call", Obj(("sessionId", "s-1"), ("server", "harbor"), ("tool", "get_series"), ("arguments", Obj(("range", "7d"))))))["error"]!;
        Assert.Equal(-32003, err["code"]!.GetValue<int>());
        Assert.Empty(host.Session.AppCalls);
        var call = asked!["toolCall"]!;
        Assert.Equal("harbor view wants to call get_series", call.Str("title"));
        Assert.Equal("7d", call["rawInput"]!.Str("range"));
        Assert.Equal("get_series", call["_meta"]!.Str("toolName"));
        Assert.Equal("harbor", call["_meta"]!["mcpApp"]!.Str("server"));
        Assert.Equal(3, asked["options"]!.AsArray().Count);
        await wire.CloseAsync();
    }

    [Fact]
    public async Task Allow_once_asks_again_and_always_allow_covers_that_tool_for_the_session()
    {
        var (wire, host) = Start();
        host.Session.McpApps = true;
        await wire.ResultAsync("initialize", OptIn());
        await wire.ResultAsync("session/new", Obj(("cwd", "/w")));
        var asks = 0;
        var answer = "allow_once";
        wire.OnAgentRequest = _ => { asks++; return Obj(("outcome", Obj(("outcome", "selected"), ("optionId", answer)))); };
        JsonObject Call(string tool) => Obj(("sessionId", "s-1"), ("server", "harbor"), ("tool", tool), ("arguments", Obj(("range", "24h"))));

        var res = await wire.ResultAsync("_fleet/mcp_app/call", Call("get_series"));
        Assert.Equal("series ok", res["content"]![0]!.Str("text"));
        await wire.ResultAsync("_fleet/mcp_app/call", Call("get_series"));
        Assert.Equal(2, asks);

        answer = "allow_always";
        await wire.ResultAsync("_fleet/mcp_app/call", Call("get_series"));
        await wire.ResultAsync("_fleet/mcp_app/call", Call("get_series"));
        Assert.Equal(3, asks);
        await wire.ResultAsync("_fleet/mcp_app/call", Call("set_range"));
        Assert.Equal(4, asks);

        Assert.Equal(5, host.Session.AppCalls.Count);
        Assert.All(host.Session.AppCalls, c => Assert.Equal("harbor", c.Server));
        Assert.Equal("24h", host.Session.AppCalls[0].Args!.Str("range"));
        await wire.CloseAsync();
    }
}

public class McpAppServerConfigTests
{
    private static readonly IReadOnlyList<WeaveCopilot.Sdk.AcpMcpServer> One = [new("harbor", "http://127.0.0.1:1/mcp", new Dictionary<string, string>())];

    [Fact]
    public void With_views_on_a_server_lists_all_its_tools_so_a_view_can_start_it_and_otherwise_nothing_changes()
    {
        Assert.Equal(["*"], WeaveCopilot.Sdk.SdkHost.ToSdk(One, mcpApps: true)!["harbor"].Tools);
        Assert.Null(WeaveCopilot.Sdk.SdkHost.ToSdk(One)!["harbor"].Tools);
    }
}
