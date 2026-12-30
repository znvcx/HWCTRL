using System.Net;
using System.Text.Json;
using HwCtrl.Core;
using Xunit;

[Trait("Category", "Integration")]
public sealed class TelemetryTests : IDisposable
{
    readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("hwctrl-comptage");
    readonly HttpListener _central = new();
    readonly string _url;
    readonly List<JsonElement> _received = [];
    volatile int _answer = 200;

    public TelemetryTests()
    {
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0)) { probe.Start(); _url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/"; }
        _central.Prefixes.Add(_url);
        _central.Start();
        _ = Task.Run(async () =>
        {
            while (_central.IsListening)
            {
                HttpListenerContext c;
                try { c = await _central.GetContextAsync(); } catch (Exception) { return; }
                using var reader = new StreamReader(c.Request.InputStream);
                using var body = JsonDocument.Parse(await reader.ReadToEndAsync());
                lock (_received) _received.Add(body.RootElement.Clone());
                c.Response.StatusCode = _answer;
                c.Response.OutputStream.Write(_answer == 200 ? "{\"ok\":true}"u8 : "{}"u8);
                c.Response.Close();
            }
        });
    }

    Telemetry Create(string? url = null) => new(_directory.FullName, url ?? _url);
    static string[] Fields(JsonElement e) => [.. e.EnumerateObject().Select(p => p.Name).Order()];

    [Fact]
    public async Task Nothing_is_sent_before_an_answer_nor_after_a_no()
    {
        using var t = Create();
        Assert.True(t.Current.Ask);
        await t.Sync();
        Assert.Empty(_directory.GetFiles());
        await t.Set(false);
        Assert.False(t.Current.Ask);
        Assert.False(t.Current.Enabled);
        Assert.Empty(_received);
    }

    [Fact]
    public async Task Yes_sends_only_the_announced_fields_once_a_week()
    {
        using var t = Create();
        await t.Set(true);
        await t.Set(true);
        using (var again = Create()) await again.Sync();
        var sent = Assert.Single(_received);
        Assert.Equal(["app", "instance", "version"], Fields(sent));
        Assert.Equal("hwctrl", sent.GetProperty("app").GetString());
        Assert.Matches(@"^\d+\.\d+\.\d+$", sent.GetProperty("version").GetString()!);
        Assert.Matches("^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$", sent.GetProperty("instance").GetString()!);
        Assert.NotNull(t.Current.LastSentAt);

        var file = Path.Combine(_directory.FullName, "participation.json");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!;
        node["lastSentAt"] = DateTime.UtcNow.AddDays(-8);
        File.WriteAllText(file, node.ToJsonString());
        await t.Sync();
        Assert.Equal(2, _received.Count);
    }

    [Fact]
    public async Task Stopping_withdraws_the_installation_and_a_new_yes_uses_another_number()
    {
        using var t = Create();
        await t.Set(true);
        await t.Set(false);
        Assert.Equal(["instance", "retirer"], Fields(_received[1]));
        var first = _received[0].GetProperty("instance").GetString();
        Assert.Equal(first, _received[1].GetProperty("instance").GetString());
        await t.Set(true);
        Assert.NotEqual(first, _received[2].GetProperty("instance").GetString());
    }

    [Fact]
    public async Task A_failing_service_keeps_the_choice_and_the_withdrawal()
    {
        using var t = Create();
        await t.Set(true);
        _answer = 500;
        await t.Set(false);
        Assert.False(t.Current.Enabled);
        _answer = 200;
        await t.Sync();
        Assert.True(_received[^1].GetProperty("retirer").GetBoolean());
        var count = _received.Count;
        await t.Sync();
        Assert.Equal(count, _received.Count);
    }

    [Fact]
    public async Task An_empty_address_disables_everything()
    {
        using var t = Create("");
        Assert.False(t.Current.Available);
        Assert.False(t.Current.Ask);
        await t.Set(true);
        Assert.Empty(_received);
    }

    public void Dispose() { _central.Close(); _directory.Delete(recursive: true); }
}
