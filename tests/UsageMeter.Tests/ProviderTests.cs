using System.Net;
using System.Text.Json;
using UsageMeter.Core;
using UsageMeter.Core.Providers;

namespace UsageMeter.Tests;

public sealed class ProviderTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 22, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Directory.CreateTempSubdirectory("usage-meter-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Write(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement;
    private static ProviderConfig Config(params (string, string)[] o) => new() { Type = "x", Options = o.ToDictionary(p => p.Item1, p => p.Item2) };

    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }

    private sealed class FakeHttp(Func<HttpRequestMessage, (HttpStatusCode, string)> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var (code, body) = reply(r);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public void Status_line_cache_hides_a_window_that_has_reset()
    {
        var path = Write("c.json", $$$$$$$$"""
            {"fetchedAt":{{{{{{{{Now.AddHours(-2).ToUnixTimeMilliseconds()}}}}}}}},"rate_limits":{
              "five_hour":{"used_percentage":90,"resets_at":{{{{{{{{Now.AddMinutes(-1).ToUnixTimeSeconds()}}}}}}}}},
              "seven_day":{"used_percentage":25,"resets_at":{{{{{{{{Now.AddDays(1).ToUnixTimeSeconds()}}}}}}}}}}}
            """);
        var s = ClaudeCodeProvider.ReadStatusLineCache(path, Now)!;
        Assert.Null(s.Metrics[0].Percent);
        Assert.Equal(25, s.Metrics[1].Percent);
        Assert.Equal("7 days", s.Headline(Now)!.Label);
    }

    [Fact]
    public void Desktop_history_uses_the_newest_sample_and_flags_it_as_old()
    {
        var path = Write("h.json", $$$$$$$$"""
            {"samples":[{"t":{{{{{{{{Now.AddDays(-3).ToUnixTimeMilliseconds()}}}}}}}},"u":{"fh":22,"sd":14}},
                        {"t":{{{{{{{{Now.AddDays(-9).ToUnixTimeMilliseconds()}}}}}}}},"u":{"fh":1,"sd":99}}]}
            """);
        var s = ClaudeCodeProvider.ReadDesktopHistory(path, Now)!;
        Assert.Null(s.Metrics[0].Percent);
        Assert.Equal(14, s.Metrics[1].Percent);
        Assert.Equal(Now.AddDays(-3), s.AsOf);
    }

    [Fact]
    public async Task Claude_takes_the_newest_reading_and_counts_each_message_once()
    {
        Write("usage-cache.json", $$$$$$$$"""{"fetchedAt":{{{{{{{{Now.AddMinutes(-5).ToUnixTimeMilliseconds()}}}}}}}},"rate_limits":{"five_hour":{"used_percentage":40,"resets_at":{{{{{{{{Now.AddHours(1).ToUnixTimeSeconds()}}}}}}}}}}}""");
        var history = Write("h.json", $$$$$$$$"""{"samples":[{"t":{{{{{{{{Now.AddHours(-2).ToUnixTimeMilliseconds()}}}}}}}},"u":{"fh":5,"sd":5}}]}""");
        string Line(string id, DateTimeOffset at, int output) =>
            $$$$$$$$"""{"type":"assistant","timestamp":"{{{{{{{{at:O}}}}}}}}","message":{"id":"{{{{{{{{id}}}}}}}}","usage":{"input_tokens":10,"cache_creation_input_tokens":100,"cache_read_input_tokens":5000,"output_tokens":{{{{{{{{output}}}}}}}}}}}""" + "\n";
        var log = Write("projects/p/a.jsonl", Line("m1", Now.AddHours(-1), 1) + Line("m1", Now.AddHours(-1), 90) + Line("m2", Now.AddDays(-2), 90) + "not json \"usage\"\n");
        Write("projects/p/fork.jsonl", Line("m1", Now.AddHours(-1), 90));
        foreach (var f in Directory.GetFiles(_dir, "*.jsonl", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(f, Now.UtcDateTime);

        // No configDir option would mean the real ~/.claude, so the history file is checked separately above.
        var tokens = new TranscriptTokens();
        var (five, week) = tokens.Read(Path.Combine(_dir, "projects"), Now, default);
        Assert.Equal(new TokenCount(200, 5000), five);
        Assert.Equal(new TokenCount(400, 10000), week);

        // A half-written line must wait until it is complete.
        var extra = Line("m3", Now.AddMinutes(-1), 90);
        File.AppendAllText(log, extra[..40]);
        Assert.Equal(200, tokens.Read(Path.Combine(_dir, "projects"), Now, default).FiveHours.Fresh);
        File.AppendAllText(log, extra[40..]);
        Assert.Equal(400, tokens.Read(Path.Combine(_dir, "projects"), Now, default).FiveHours.Fresh);

        var s = await new ClaudeCodeProvider(history, new Clock(), (_, _) => Task.FromResult<UsageSnapshot?>(null)).ReadAsync(Config(("configDir", _dir)), default);
        Assert.Equal(40, s.Headline(Now)!.Percent);
    }

    [Fact]
    public void Claude_cli_answer_becomes_live_limits()
    {
        var usage = Json("""
            {"type":"control_response","response":{"subtype":"success","request_id":"usage","response":{"subscription_type":"pro","rate_limits_available":true,
              "rate_limits":{"five_hour":{"utilization":21,"resets_at":"2026-12-15T00:50:00Z"},"seven_day":{"utilization":37,"resets_at":"2026-12-16T05:00:00Z"},
                "seven_day_opus":null,"model_scoped":[{"display_name":"Fable","utilization":5,"resets_at":null}]}}}}
            """);
        var s = ClaudeCli.Parse(usage, Json("""{"response":{"response":{"account":{"email":"a@b.c"}}}}"""), Now)!;
        Assert.Equal(["5 hours", "7 days", "7 days, Fable"], s.Metrics.Select(m => m.Label));
        Assert.Equal(37, s.Headline(Now)!.Percent);
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 0, 50, 0, TimeSpan.Zero), s.Metrics[0].ResetsAt);
        Assert.Equal(("pro", "a@b.c"), (s.Plan, s.Account));

        // Signed out, or a version that answers with an error.
        Assert.Null(ClaudeCli.Parse(Json("""{"response":{"response":{"rate_limits_available":false,"rate_limits":null}}}"""), default, Now));
        Assert.Null(ClaudeCli.Parse(Json("""{"response":{"subtype":"error","error":"unknown"}}"""), default, Now));
    }

    [Fact]
    public void Status_line_capture_round_trips()
    {
        var cache = Path.Combine(_dir, "usage-cache.json");
        var line = StatusLineCapture.Run($$$$$$$$"""{"model":{"display_name":"Opus"},"rate_limits":{"five_hour":{"used_percentage":23.5,"resets_at":{{{{{{{{Now.AddHours(1).ToUnixTimeSeconds()}}}}}}}}}}}""", cache, Now);
        Assert.Equal("Opus  5h 24% · 7d --", line);
        Assert.Equal(23.5, ClaudeCodeProvider.ReadStatusLineCache(cache, Now)!.Metrics[0].Percent);
        File.Delete(cache);
        Assert.Equal("Claude", StatusLineCapture.Run("{}", cache, Now));
        Assert.False(File.Exists(cache));
    }

    [Fact]
    public void Copilot_premium_requests_paid_plan()
    {
        var json = JsonDocument.Parse("""
            {"login":"octo","copilot_plan":"individual_pro","quota_reset_date":"2027-01-01",
             "quota_snapshots":{
               "chat":{"entitlement":0,"remaining":0,"percent_remaining":100,"unlimited":true},
               "completions":{"entitlement":0,"remaining":0,"percent_remaining":100,"unlimited":true},
               "premium_interactions":{"entitlement":300,"remaining":210,"percent_remaining":70.0,"unlimited":false}}}
            """).RootElement;
        var s = CopilotProvider.Parse(json, Now);
        var m = Assert.Single(s.Metrics);
        Assert.Equal(("Premium requests", 30.0, "90 of 300"), (m.Label, m.Percent!.Value, m.Value));
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), m.ResetsAt);
        Assert.Equal(("Individual Pro", "octo"), (s.Plan, s.Account));
    }

    [Fact]
    public void Copilot_free_plan_counts_down_monthly_amounts()
    {
        var json = JsonDocument.Parse("""
            {"copilot_plan":"free","limited_user_reset_date":"2027-01-05",
             "monthly_quotas":{"chat":50,"completions":2000},"limited_user_quotas":{"chat":40,"completions":1500}}
            """).RootElement;
        var s = CopilotProvider.Parse(json, Now);
        Assert.Equal([("Chat", 20.0), ("Completions", 25.0)], s.Metrics.Select(m => (m.Label, m.Percent!.Value)));
    }

    [Fact]
    public void Copilot_free_plan_in_snapshots_skips_empty_premium_allowance()
    {
        var json = JsonDocument.Parse("""
            {"access_type_sku":"free_limited_copilot","copilot_plan":"individual","quota_reset_date_utc":"2027-01-01T00:00:00Z",
             "quota_snapshots":{
               "chat":{"entitlement":200,"remaining":150,"percent_remaining":75.0,"unlimited":false},
               "completions":{"entitlement":2000,"remaining":2000,"percent_remaining":100.0,"unlimited":false},
               "premium_interactions":{"entitlement":0,"remaining":0,"percent_remaining":0.0,"unlimited":false}}}
            """).RootElement;
        var s = CopilotProvider.Parse(json, Now);
        Assert.Equal("Free", s.Plan);
        Assert.Equal([("Chat", 25.0), ("Completions", 0.0)], s.Metrics.Select(m => (m.Label, m.Percent!.Value)));
    }

    [Fact]
    public void Codex_credit_limit_and_windows()
    {
        var limits = Json("""
            {"id":2,"result":{"rateLimits":{"planType":"business"},"rateLimitsByLimitId":{
              "codex":{"primary":null,"individualLimit":{"limit":"800","used":"358.112","resetsAt":1799020800}},
              "x":{"limitName":"Spark","primary":{"usedPercent":12,"windowDurationMins":300,"resetsAt":1799020800},"secondary":{"usedPercent":3,"windowDurationMins":10080}}}}}
            """);
        var s = CodexProvider.Parse(limits, default, default, Now);
        Assert.Equal("business", s.Plan);
        Assert.Equal(44.764, s.Metrics[0].Percent!.Value, 3);
        Assert.Equal("358 of 800 credits", s.Metrics[0].Value);
        Assert.Equal(["Credit limit", "Spark: 5 hours", "Spark: 7 days"], s.Metrics.Select(m => m.Label));
    }

    [Fact]
    public void Codex_token_totals_say_how_far_they_go()
    {
        var limits = Json("""{"id":2,"result":{"rateLimits":{}}}""");
        var usage = Json("""{"id":4,"result":{"dailyUsageBuckets":[{"startDate":"2026-11-01","tokens":9000000},{"startDate":"2026-12-10","tokens":1000000},{"startDate":"2026-12-11","tokens":500000}]}}""");
        var m = Assert.Single(CodexProvider.Parse(limits, default, usage, Now).Metrics);
        Assert.StartsWith(Format.Tokens(1_500_000) + " (to ", m.Value);
    }

    [Fact]
    public void Codex_errors_are_reported()
    {
        Assert.Throws<ProviderException>(() => CodexProvider.Parse(default, default, default, Now));
        var e = Assert.Throws<ProviderException>(() => CodexProvider.Parse(Json("""{"id":2,"error":{"message":"not signed in"}}"""), default, default, Now));
        Assert.Contains("not signed in", e.Message);
    }

    [Fact]
    public async Task Anthropic_costs_are_cents_and_follow_pages()
    {
        var http = new HttpClient(new FakeHttp(r =>
        {
            Assert.Equal("k", r.Headers.GetValues("x-api-key").Single());
            Assert.Contains("starting_at=2026-12-01T00:00:00Z", r.RequestUri!.Query);
            return (HttpStatusCode.OK, r.RequestUri.Query.Contains("page=p2")
                ? """{"data":[{"results":[{"amount":"500"}]}],"has_more":false,"next_page":null}"""
                : """{"data":[{"results":[{"amount":"1000.5"},{"amount":"999.5"}]},{"results":[]}],"has_more":true,"next_page":"p2"}""");
        }));
        var s = await new AnthropicCostProvider(http, new Clock()).ReadAsync(Config(("apiKey", "k"), ("monthlyBudget", "100")), default);
        Assert.Equal(25, s.Metrics[0].Percent!.Value, 6);
    }

    [Fact]
    public async Task OpenAi_costs_are_dollars_and_a_bad_key_is_explained()
    {
        var ok = new HttpClient(new FakeHttp(_ => (HttpStatusCode.OK, """{"data":[{"results":[{"amount":{"value":1.5,"currency":"usd"}}]}],"has_more":false}""")));
        var s = await new OpenAiCostProvider(ok, new Clock()).ReadAsync(Config(("apiKey", "k")), default);
        Assert.Null(s.Metrics[0].Percent);
        Assert.Contains("1.50", s.Metrics[0].Value);

        var bad = new HttpClient(new FakeHttp(_ => (HttpStatusCode.Unauthorized, "")));
        await Assert.ThrowsAsync<ProviderException>(() => new OpenAiCostProvider(bad).ReadAsync(Config(("apiKey", "k")), default));
    }

    [Theory]
    [InlineData("OpenRouter", """{"data":{"limit":500,"limit_remaining":400,"usage":9999}}""", 20.0)]
    [InlineData("OpenRouter", """{"data":{"limit":null,"limit_remaining":null,"usage":12}}""", null)]
    [InlineData("DeepSeek", """{"balance_infos":[{"total_balance":"110.00"}]}""", null)]
    public void Presets_read_their_documented_answers(string preset, string json, double? percent)
    {
        var m = HttpJsonProvider.Read(Json(json), ProviderCatalog.Presets.Single(p => p.Title == preset).ToConfig());
        Assert.Equal(percent, m.Percent);
        Assert.NotNull(m.Value);
    }

    [Fact]
    public async Task Keys_are_not_sent_over_plain_http()
    {
        var http = new HttpClient(new FakeHttp(_ => throw new InvalidOperationException("sent")));
        await Assert.ThrowsAsync<ProviderException>(() => new HttpJsonProvider(http).ReadAsync(Config(("url", "http://example.com"), ("apiKey", "k")), default));
    }

    [Fact]
    public async Task Command_output_becomes_metrics()
    {
        var script = Write("u.cmd", "@echo {\"plan\":\"Pro\",\"metrics\":[{\"label\":\"Credits\",\"percent\":42}]}\r\n");
        var s = await new CommandProvider().ReadAsync(Config(("command", script)), default);
        Assert.Equal(42, s.Headline(Now)!.Percent);
        var fail = Write("f.cmd", "@exit /b 3\r\n");
        await Assert.ThrowsAsync<ProviderException>(() => new CommandProvider().ReadAsync(Config(("command", fail)), default));
    }
}

public sealed class StripTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 22, 0, 0, TimeSpan.Zero);
    private static readonly UsageSnapshot Claude = new()
    {
        Metrics =
        [
            new("5 hours", 25, null, Now.AddHours(2), IsLimit: true),
            new("7 days", 38, null, Now.AddDays(1), IsLimit: true),
            new("7 days, Opus", 90, null, Now.AddMinutes(-1), IsLimit: true), // already reset
            new("Tokens, last 7 days", Value: "1.6M"),
        ],
    };

    [Fact]
    public void Every_live_limit_or_one_at_a_time()
    {
        Assert.Equal(["5 hours", "7 days"], Claude.ForStrip(StripLimits.All, 0, Now).Select(m => m.Label));
        Assert.Equal(["7 days"], Claude.ForStrip(StripLimits.Highest, 0, Now).Select(m => m.Label));
        Assert.Equal(["5 hours", "7 days", "5 hours"], Enumerable.Range(0, 3).Select(t => Claude.ForStrip(StripLimits.Rotate, t, Now).Single().Label));
        Assert.Empty(new UsageSnapshot().ForStrip(StripLimits.Rotate, 3, Now));
    }

    [Theory]
    [InlineData("5 hours", "5h")]
    [InlineData("7 days", "7d")]
    [InlineData("7 days, Opus", "7d Opus")]
    [InlineData("Spark: 30 minutes", "Spark 30m")]
    [InlineData("Credit limit", "credits")]
    [InlineData("Premium requests", "premium")]
    public void Labels_are_shortened(string label, string expected) => Assert.Equal(expected, Format.Short(label));

    [Fact]
    public void The_choice_is_saved_by_name() =>
        Assert.Contains("\"stripLimits\": \"rotate\"", JsonSerializer.Serialize(new AppConfig { StripLimits = StripLimits.Rotate }, ConfigStore.Json));
}

public sealed class PlacementTests
{
    private static readonly PixelRect Area = new(0, 0, 1920, 1032);

    [Fact]
    public void Default_sits_above_the_tray() => Assert.Equal((1755, 989), new WidgetAnchor().Position(157, 35, Area));

    [Theory]
    [InlineData(1758, 990, 1755, 989)] // near the corner: snaps
    [InlineData(5, 400, 8, 400)]       // near the left edge
    [InlineData(700, 600, 700, 600)]   // anywhere else: stays put
    public void A_dropped_strip_stays_where_it_was_put(int x, int y, int expectedX, int expectedY) =>
        Assert.Equal((expectedX, expectedY), WidgetAnchor.FromDrop(new(x, y, x + 157, y + 35), Area, null).Position(157, 35, Area));

    [Fact]
    public void Anchoring_survives_growth_a_smaller_screen_and_saving()
    {
        var anchor = WidgetAnchor.FromDrop(new(1600, 900, 1757, 935), Area, "M");
        Assert.Equal(1757 - 300, anchor.Position(300, 35, Area).X); // grows away from its corner
        Assert.Equal((0, 0), anchor.Position(157, 35, new(0, 0, 160, 60)));
        var json = JsonSerializer.Serialize(new AppConfig { WidgetAnchor = anchor }, ConfigStore.Json);
        Assert.Equal(anchor, JsonSerializer.Deserialize<AppConfig>(json, ConfigStore.Json)!.WidgetAnchor);
    }

    [Theory]
    [InlineData(1755, 989)]
    [InlineData(1521, 1038)] // on the taskbar
    [InlineData(8, 8)]
    [InlineData(700, 500)]
    public void The_panel_never_covers_the_strip(int x, int y)
    {
        var strip = new PixelRect(x, y, x + 157, y + 35);
        var (px, py) = WidgetAnchor.Beside(strip, 340, 412, Area);
        Assert.True(py + 412 <= strip.Top || py >= strip.Bottom);
        Assert.InRange(px, 0, 1920 - 340);
        Assert.InRange(py, 0, 1032 - 412);
    }
}

public sealed class MonitorTests
{
    [Fact]
    public void Reset_times_round_to_the_minute() =>
        Assert.Equal(Format.Reset(Now.AddHours(1), Now).Split('(')[0], Format.Reset(Now.AddHours(1).AddMilliseconds(-400), Now).Split('(')[0]);

    private static readonly DateTimeOffset Now = new(2026, 12, 14, 22, 0, 0, TimeSpan.Zero);

    private sealed class Fake(Func<UsageSnapshot> read) : IUsageProvider
    {
        public Task<UsageSnapshot> ReadAsync(ProviderConfig c, CancellationToken ct) => Task.FromResult(read());
    }

    private sealed class Reverse : ISecretProtector
    {
        public string Protect(string s) => new([.. s.Reverse()]);
        public string Unprotect(string s) => Protect(s);
    }

    [Fact]
    public async Task Alerts_fire_once_per_level_and_again_after_a_reset()
    {
        double pct = 50;
        var reset = Now.AddHours(1);
        var monitor = new UsageMonitor(null, _ => new Fake(() => new() { Metrics = [new("5 hours", pct, null, reset)] }));
        var config = new AppConfig { Providers = [new() { Type = "a" }] };
        async Task<int> Alerts(double p) { pct = p; await monitor.RefreshAsync(config); return monitor.TakeAlerts(config, Now).Count; }

        Assert.Equal(0, await Alerts(50));
        Assert.Equal(1, await Alerts(82));
        reset = reset.AddSeconds(1); // jitter
        Assert.Equal(0, await Alerts(85));
        Assert.Equal(1, await Alerts(96));
        reset = reset.AddHours(5);
        Assert.Equal(1, await Alerts(82));
    }

    [Fact]
    public async Task One_failing_provider_does_not_affect_others_and_the_fullest_leads()
    {
        var monitor = new UsageMonitor(null, t => t switch
        {
            "bad" => new Fake(() => throw new InvalidOperationException("boom")),
            "low" => new Fake(() => new() { Metrics = [new("m", 10)] }),
            "high" => new Fake(() => new() { Metrics = [new("m", 70)] }),
            _ => null,
        });
        var config = new AppConfig { Providers = [new() { Id = "b", Type = "bad" }, new() { Id = "l", Type = "low" }, new() { Id = "h", Type = "high" }, new() { Id = "u", Type = "?" }] };
        await monitor.RefreshAsync(config);
        Assert.Equal("boom", monitor.Latest("b")!.Note);
        Assert.Equal(ProviderStatus.Error, monitor.Latest("u")!.Status);
        Assert.Equal("h", monitor.Headline(config, Now)!.Id);
        config.PinnedProviderId = "l";
        Assert.Equal("l", monitor.Headline(config, Now)!.Id);
    }

    [Fact]
    public void Secrets_are_encrypted_at_rest_and_env_references_expand()
    {
        var stored = Secrets.ForStorage("abc", new Reverse());
        Assert.Equal("dpapi:cba", stored);
        Assert.Equal("${env:PATH}", Secrets.ForStorage("${env:PATH}", new Reverse()));
        var resolved = Secrets.Resolve(new() { Options = { ["a"] = stored, ["b"] = "${env:PATH}" } }, new Reverse());
        Assert.Equal("abc", resolved.Option("a"));
        Assert.DoesNotContain("env:", resolved.Option("b"));
        Assert.Throws<ProviderException>(() => Secrets.Resolve(new() { Options = { ["a"] = "${env:NOPE_NOT_SET}" } }, null));
    }

    [Fact]
    public void A_broken_config_file_is_not_overwritten()
    {
        var dir = Directory.CreateTempSubdirectory("usage-meter-").FullName;
        var store = new ConfigStore(dir);
        Assert.Equal(2, store.Load().Providers.Count);
        File.WriteAllText(store.FilePath, "{ oops");
        Assert.Throws<JsonException>(store.Load);
        Assert.Equal("{ oops", File.ReadAllText(store.FilePath));
        Directory.Delete(dir, true);
    }
}
