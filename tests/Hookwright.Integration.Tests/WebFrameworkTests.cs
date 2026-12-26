using System.Reflection;

using Hookwright.Core.Configuration;
using Hookwright.EntityFrameworkCore;
using Hookwright.PostgreSql;
using Hookwright.Signing;
using Hookwright.Sqlite;
using Hookwright.SqlServer;

namespace Hookwright.Integration.Tests;

public sealed class WebFrameworkTests
{
    private static readonly Assembly[] WhatAWorkerLoads =
    [
        typeof(HookwrightBuilder).Assembly,
        typeof(HookwrightOptions).Assembly,
        typeof(WebhookSecret).Assembly,
        typeof(HookwrightDbContext).Assembly,
        typeof(SqliteDeliveryLeaseStore).Assembly,
        typeof(PostgresDeliveryLeaseStore).Assembly,
        typeof(SqlServerDeliveryLeaseStore).Assembly,
        typeof(WebFrameworkTests).Assembly
    ];

    [Fact]
    public void WhatAWorkerLoads_Always_ReferencesNothingOfAspNetCore()
    {
        string[] web =
        [
            .. WhatAWorkerLoads
                .SelectMany(assembly => assembly.GetReferencedAssemblies()
                    .Select(reference => reference.Name)
                    .OfType<string>()
                    .Where(name => name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)
                        && !name.StartsWith("Microsoft.AspNetCore.DataProtection", StringComparison.Ordinal))
                    .Select(name => $"{assembly.GetName().Name} references {name}"))
        ];

        web.ShouldBeEmpty();
    }

    [Fact]
    public void ThisTestHost_Always_RunsOnTheBaseFrameworkAlone()
    {
        string frameworks = File.ReadAllText(
            Path.ChangeExtension(typeof(WebFrameworkTests).Assembly.Location, ".runtimeconfig.json"));

        frameworks.ShouldContain("Microsoft.NETCore.App");
        frameworks.ShouldNotContain("Microsoft.AspNetCore");
    }
}