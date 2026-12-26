using System.Security.Cryptography;

using Hookwright.Core.Endpoints;
using Hookwright.Hosting;
using Hookwright.Signing;

using Microsoft.AspNetCore.DataProtection;

namespace Hookwright.Extensions.Hosting.Tests.Hosting;

public sealed class DataProtectionSecretProtectorTests
{
    [Fact]
    public void Protect_Always_StoresWhatOnlyUnprotectTurnsBackIntoTheKey()
    {
        DataProtectionSecretProtector protector = new(new EphemeralDataProtectionProvider());
        WebhookSecret secret = WebhookSecret.Generate();

        string kept = protector.Protect(secret);

        kept.ShouldNotContain(Convert.ToBase64String(secret.Key));
        kept.Length.ShouldBeLessThanOrEqualTo(EndpointSecret.MaxProtectedKeyLength);
        protector.Unprotect(kept).Reveal().ShouldBe(secret.Reveal());
    }

    [Fact]
    public void Unprotect_GivenAKeyRingThatDoesNotHoldTheKey_Throws()
    {
        string kept = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider()).Protect(WebhookSecret.Generate());
        DataProtectionSecretProtector elsewhere = new(new EphemeralDataProtectionProvider());

        Should.Throw<CryptographicException>(() => elsewhere.Unprotect(kept));
    }

    [Fact]
    public void Unprotect_GivenWhatWasProtectedForAnotherPurpose_Throws()
    {
        EphemeralDataProtectionProvider provider = new();
        string other = provider.CreateProtector("Something.Else").Protect(WebhookSecret.Generate().Reveal());

        Should.Throw<CryptographicException>(() => new DataProtectionSecretProtector(provider).Unprotect(other));
    }

    [Fact]
    public void Unprotect_GivenAKeyThatWasNeverProtected_Throws()
    {
        DataProtectionSecretProtector protector = new(new EphemeralDataProtectionProvider());

        Should.Throw<CryptographicException>(() => protector.Unprotect(WebhookSecret.Generate().Reveal()));
    }

    [Fact]
    public void Unprotect_GivenProtectedTextThatIsNotAKey_Throws()
    {
        EphemeralDataProtectionProvider provider = new();
        string kept = provider.CreateProtector(DataProtectionSecretProtector.Purpose).Protect("not a key");

        Should.Throw<FormatException>(() => new DataProtectionSecretProtector(provider).Unprotect(kept));
    }
}