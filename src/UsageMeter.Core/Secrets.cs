using System.Text.RegularExpressions;

namespace UsageMeter.Core;

/// <summary>Encrypts option values at rest. The app supplies a Windows DPAPI implementation.</summary>
public interface ISecretProtector
{
    string Protect(string plain);
    string Unprotect(string cipher);
}

public static partial class Secrets
{
    public const string Prefix = "dpapi:";

    public static bool IsProtected(string? value) => value?.StartsWith(Prefix, StringComparison.Ordinal) == true;

    /// <summary>Copies the config with ${env:NAME} expanded and encrypted values decrypted, for one read.</summary>
    public static ProviderConfig Resolve(ProviderConfig config, ISecretProtector? protector)
    {
        var options = new Dictionary<string, string>();
        foreach (var (key, value) in config.Options)
        {
            if (IsProtected(value))
            {
                try
                {
                    options[key] = protector!.Unprotect(value[Prefix.Length..]);
                }
                catch (Exception)
                {
                    throw new ProviderException($"The saved {key} can't be decrypted on this PC. Enter it again in Settings.");
                }
            }
            else
            {
                options[key] = EnvRef().Replace(value ?? "", m =>
                    Environment.GetEnvironmentVariable(m.Groups[1].Value)
                    ?? throw new ProviderException($"Environment variable {m.Groups[1].Value} is not set."));
            }
        }
        return new ProviderConfig
        {
            Id = config.Id, Type = config.Type, Name = config.Name, Badge = config.Badge,
            Color = config.Color, Enabled = config.Enabled, Options = options,
        };
    }

    /// <summary>Encrypts a secret the user typed. Environment references stay readable.</summary>
    public static string ForStorage(string value, ISecretProtector protector) =>
        value.Length == 0 || IsProtected(value) || EnvRef().IsMatch(value) ? value : Prefix + protector.Protect(value);

    [GeneratedRegex(@"\$\{env:([^}]+)\}")]
    private static partial Regex EnvRef();
}
