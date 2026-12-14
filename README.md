# AI Usage Meter

A Windows tray app (.NET 10) that shows how much of your Claude Code, Codex and other metered AI allowances you have used.

- **The usage strip** shows every provider and is always visible. It starts above the tray. Drag it anywhere: it stays anchored to the nearest screen corner, or rides on the taskbar if you drop it there. Click it for details, right-click for the menu. **Position > Lock in place** prevents accidental moves. **Limits shown** picks whether it shows every limit (such as 5 hours and 7 days), takes turns, or shows only the highest. **Layout** stacks the providers side by side or top to bottom.
- **In the tray:** an icon with one percentage: the provider closest to its limit, or one you choose. On first run it moves itself out of the hidden icons menu.
- **Alerts** at 80% and 95%, once per limit period. Both thresholds can be changed.

## Install it

Download the setup program from [ai-usage-meter-installer](https://github.com/pmillsaps/ai-usage-meter-installer/releases/latest). It needs no admin rights. The installed version tells you when there is a new version and installs it when you say so; to have it update without asking, right-click the strip and choose **Updates > Install without asking**.

## Build it yourself

```powershell
dotnet publish src/UsageMeter.App -c Release -o publish
```

Then start `publish\AIUsageMeter.exe`. To start it with Windows, use Settings > General. Starting it a second time opens the panel.

## Where the numbers come from

| Provider | Source |
| --- | --- |
| Claude Code limits | Live from the `claude` command, using its own sign-in. If it is signed out: the newest of `~/.claude/usage-cache.json` and the Claude desktop app's `plan-usage-history.json` |
| Claude Code tokens | Session transcripts in `~/.claude/projects` |
| Codex | `codex app-server`, using Codex's own sign-in |
| GitHub Copilot | Copilot's monthly allowances (premium requests), from the quota feed the Copilot editor extensions use. Signs in with the GitHub CLI (`gh`), or a token you enter. That feed isn't officially documented, so GitHub may change it. |
| OpenAI / Anthropic API spend | The official cost reports. They need an organization **admin** key |
| OpenRouter, DeepSeek | Their key and balance APIs (presets of "Custom web API") |
| Custom web API | Any JSON endpoint, with paths such as `data.usage` or `items[0].left` |
| Custom script | Any program that prints JSON |

The app never reads the login tokens of Claude Code or Codex. For Copilot it asks the GitHub CLI for its token and sends it only to api.github.com. Keys you type in are encrypted with Windows DPAPI for your user account. You can also enter `${env:NAME}` to use an environment variable.

### Live Claude limits

Right-click the usage strip and choose **Account > Claude Code > Login**. The terminal `claude` has its own sign-in, separate from the Claude desktop app's. Once it is signed in, every refresh asks it for the current limits. This sends no prompt and uses no tokens. Anthropic marks that request as experimental, so a Claude Code update could break it; the app then falls back to the files above.

Optional backup: Claude Code also passes its limits to the status line command of terminal sessions, and this app can save them. In `~/.claude/settings.json`:

```json
"statusLine": { "type": "command", "command": "\"C:/path/to/AIUsageMeter.exe\" --statusline" }
```

The desktop app's history is updated only now and then, so the panel always shows the age of a reading.

### Several accounts

Add the provider again and set its **Config folder** (Claude) or **CODEX_HOME** (Codex).

### Custom script output

```json
{ "plan": "Pro", "note": "optional", "metrics": [
  { "label": "Monthly credits", "percent": 42, "value": "420 of 1,000", "resetsAt": 1799020800 }
] }
```

## Settings file

`%USERPROFILE%\.ai-usage-meter\config.json`. Restart the app after editing it by hand. Set `AI_USAGE_METER_HOME` to keep it elsewhere. Unexpected errors go to `error.log` in the same folder.

## Adding a provider in code

Implement `IUsageProvider` in `src/UsageMeter.Core/Providers` and add it to `ProviderCatalog`. The settings form is built from the fields listed there.

```powershell
dotnet test
```

## License

[MIT](LICENSE)
