using Hookwright.Core.Configuration;

using Microsoft.Extensions.Options;

namespace Hookwright.Hosting;

/// <summary>
/// Hands the rules the options carry to the host, which checks them as it starts.
/// </summary>
internal sealed class HookwrightOptionsValidator : IValidateOptions<HookwrightOptions>
{
    public ValidateOptionsResult Validate(string? name, HookwrightOptions options)
    {
        IReadOnlyList<string> problems = options.Validate();

        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}