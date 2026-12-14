using UsageMeter.Core.Providers;

namespace UsageMeter.Core;

public sealed record OptionField(string Key, string Label, string Hint = "", bool Secret = false, bool Multiline = false);

public sealed record ProviderType(string Type, string Description, OptionField[] Fields, Func<IUsageProvider> Create);

/// <summary>A ready-made entry for the "Add" menu.</summary>
public sealed record ProviderPreset(string Title, string Type, string Badge, string Color, Dictionary<string, string> Options)
{
    public ProviderConfig ToConfig() => new()
    {
        Type = Type, Name = Title, Badge = Badge, Color = Color, Options = new(Options),
    };
}

/// <summary>To add a provider in code: implement <see cref="IUsageProvider"/> and list it here. The settings form builds itself.</summary>
public static class ProviderCatalog
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public static readonly ProviderType[] Types =
    [
        new("claude-code", "Claude Code plan limits, live from the installed claude command using its own sign-in.",
        [
            new("executable", "Path to claude.exe", "Blank = find it automatically"),
            new("configDir", "Config folder", "Blank = ~/.claude. Set it to track a second account."),
            new("usageCache", "Status line cache", "Blank = usage-cache.json in the config folder"),
        ], () => new ClaudeCodeProvider()),

        new("codex", "Codex limits, asked of the installed Codex CLI using its own sign-in.",
        [
            new("executable", "Path to codex.exe", "Blank = find it automatically"),
            new("codexHome", "CODEX_HOME", "Blank = ~/.codex. Set it to track a second account."),
        ], () => new CodexProvider()),

        new("copilot", "GitHub Copilot monthly allowances (premium requests), using the GitHub CLI's sign-in.",
        [
            new("account", "GitHub account", "Blank = the GitHub CLI's active account"),
            new("token", "Token", "Optional, instead of the GitHub CLI", Secret: true),
            new("executable", "Path to gh.exe", "Blank = find it automatically"),
        ], () => new CopilotProvider(Http)),

        new("openai-costs", "OpenAI API spend this month (organization admin key).",
        [
            new("apiKey", "Admin key", "Or ${env:OPENAI_ADMIN_KEY} to read an environment variable", Secret: true),
            new("monthlyBudget", "Monthly budget (USD)", "Optional. Turns spend into a percentage."),
        ], () => new OpenAiCostProvider(Http)),

        new("anthropic-costs", "Anthropic API spend this month (organization admin key).",
        [
            new("apiKey", "Admin key", "Or ${env:ANTHROPIC_ADMIN_KEY} to read an environment variable", Secret: true),
            new("monthlyBudget", "Monthly budget (USD)", "Optional. Turns spend into a percentage."),
        ], () => new AnthropicCostProvider(Http)),

        new("http-json", "Any web API that returns JSON. Point the paths at the numbers you want.",
        [
            new("url", "URL", "https://…"),
            new("apiKey", "API key", "Sent as a Bearer token, unless Headers uses ${apiKey}", Secret: true),
            new("headers", "Headers", "One per line, e.g.  x-api-key: ${apiKey}", Multiline: true),
            new("label", "Metric label", "e.g. Credits"),
            new("usedPath", "Used: path", "e.g. data.usage"),
            new("limitPath", "Limit: path", "e.g. data.limit"),
            new("limit", "Limit: fixed number", "Used when the API gives no limit"),
            new("remainingPath", "Remaining: path", "e.g. balance_infos[0].total_balance"),
            new("percentPath", "Percent used: path", "If the API reports 0–100 directly"),
            new("resetPath", "Reset time: path", "Unix seconds, milliseconds or an ISO date"),
            new("unit", "Unit", "$ goes in front; anything else goes after"),
        ], () => new HttpJsonProvider(Http)),

        new("command", "Any program or script that prints usage as JSON (format in the README).",
        [
            new("command", "Program", "e.g. pwsh"),
            new("arguments", "Arguments", "e.g. -NoProfile -File C:\\scripts\\usage.ps1"),
            new("timeoutSeconds", "Timeout (seconds)", "Blank = 30"),
        ], () => new CommandProvider()),
    ];

    public static readonly ProviderPreset[] Presets =
    [
        new("Claude Code", "claude-code", "CLD", "#E8825A", []),
        new("Codex", "codex", "CDX", "#10A37F", []),
        new("GitHub Copilot", "copilot", "GHC", "#A371F7", []),
        new("OpenAI API spend", "openai-costs", "OAI", "#5B9BF3", []),
        new("Anthropic API spend", "anthropic-costs", "ANT", "#C98BDB", []),
        new("OpenRouter", "http-json", "OR", "#8C8CFF", new()
        {
            ["url"] = "https://openrouter.ai/api/v1/key", ["label"] = "Key credit",
            ["usedPath"] = "data.usage", ["limitPath"] = "data.limit",
            ["remainingPath"] = "data.limit_remaining", ["unit"] = "$",
        }),
        new("DeepSeek", "http-json", "DS", "#4D9DE0", new()
        {
            ["url"] = "https://api.deepseek.com/user/balance", ["label"] = "Balance",
            ["remainingPath"] = "balance_infos[0].total_balance",
        }),
        new("Custom web API", "http-json", "API", "#E0B04D", []),
        new("Custom script", "command", "CMD", "#9AA4B2", []),
    ];

    public static List<ProviderConfig> Defaults() => [Presets[0].ToConfig(), Presets[1].ToConfig()];

    public static ProviderType? Find(string type) => Types.FirstOrDefault(t => t.Type == type);
}
