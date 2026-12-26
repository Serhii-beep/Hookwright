using Hookwright.Core.Endpoints;
using Hookwright.Signing;

using Microsoft.AspNetCore.DataProtection;

namespace Hookwright.Hosting;

/// <summary>
/// Keeps signing keys encrypted with the host's Data Protection key ring.
/// </summary>
internal sealed class DataProtectionSecretProtector : ISecretProtector
{
    public const string Purpose = "Hookwright.EndpointSecrets.v1";

    private readonly IDataProtector _protector;

    public DataProtectionSecretProtector(IDataProtectionProvider provider)
    {
        _protector = provider.CreateProtector(Purpose);
    }

    public string Protect(WebhookSecret secret)
    {
        ArgumentNullException.ThrowIfNull(secret);

        return _protector.Protect(secret.Reveal());
    }

    public WebhookSecret Unprotect(string protectedKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(protectedKey);

        return WebhookSecret.TryParse(_protector.Unprotect(protectedKey), out WebhookSecret? secret)
            ? secret
            : throw new FormatException("Failed to parse a signing key.");
    }
}