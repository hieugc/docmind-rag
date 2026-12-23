using System.Diagnostics;
using System.Text.Json;

namespace DocMind.UnitTests;

public sealed class ArchitectureTests
{
    [Theory]
    [InlineData("Domain")]
    [InlineData("Application")]
    [InlineData("Infrastructure")]
    [InlineData("Api")]
    public async Task ReleaseDependenciesRespectLayers(string layer)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "DocMind.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        var project = Path.Combine(root.FullName, "src", $"DocMind.{layer}", $"DocMind.{layer}.csproj");
        var errors = await CheckAsync(layer, project);
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
    }

    [Theory]
    [InlineData("Domain", "ProjectReference", "DocMind.Application.csproj", false)]
    [InlineData("Application", "ProjectReference", "DocMind.Infrastructure.csproj", false)]
    [InlineData("Infrastructure", "ProjectReference", "DocMind.Api.csproj", false)]
    [InlineData("Domain", "FrameworkReference", "Microsoft.AspNetCore.App", false)]
    [InlineData("Domain", "PackageReference", "Npgsql.EntityFrameworkCore.PostgreSQL", false)]
    [InlineData("Domain", "PackageReference", "Microsoft.EntityFrameworkCore", false)]
    [InlineData("Application", "ProjectReference", "DocMind.Domain.csproj", true)]
    [InlineData("Application", "PackageReference", "Microsoft.Extensions.AI.Abstractions", true)]
    [InlineData("Infrastructure", "FrameworkReference", "Microsoft.AspNetCore.App", true)]
    public async Task DetectsEvaluatedReleaseItems(string layer, string item, string reference, bool allowed)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var project = Path.Combine(directory.FullName, $"DocMind.{layer}.csproj");
            await File.WriteAllTextAsync(project, $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <ItemGroup Condition="'$(Configuration)'=='Release'">
                    <{item} Include="{reference}" />
                  </ItemGroup>
                </Project>
                """);
            var errors = await CheckAsync(layer, project);
            if (allowed) Assert.Empty(errors);
            else Assert.Contains(reference, Assert.Single(errors));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<List<string>> CheckAsync(string layer, string project)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { "msbuild", project, "-nologo", "-p:Configuration=Release",
                "-getItem:ProjectReference,FrameworkReference,PackageReference" },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.True(process.ExitCode == 0, $"{project}: MSBuild evaluation failed. {await stderr}");
        using var result = JsonDocument.Parse(await stdout);
        var errors = new List<string>();
        foreach (var group in result.RootElement.GetProperty("Items").EnumerateObject())
        foreach (var entry in group.Value.EnumerateArray())
        {
            var reference = entry.GetProperty("Identity").GetString()!;
            if (!Allowed(layer, group.Name, reference))
                errors.Add($"{project}: forbidden {group.Name} {reference} (see AGENTS.md §4)");
        }
        return errors;
    }

    private static bool Allowed(string layer, string item, string reference)
    {
        if (item == "ProjectReference")
        {
            var target = Path.GetFileNameWithoutExtension(reference.Replace('\\', '/'));
            return target switch
            {
                "DocMind.Domain" => layer is "Application" or "Infrastructure" or "Api",
                "DocMind.Application" => layer is "Infrastructure" or "Api",
                "DocMind.Infrastructure" => layer == "Api",
                _ => false
            };
        }
        if (layer != "Domain") return true;
        if (item == "FrameworkReference") return reference == "Microsoft.NETCore.App";

        // Only block known web and persistence dependencies, including provider subpackages.
        string[] adapters = ["Microsoft.AspNetCore", "Microsoft.EntityFrameworkCore", "Npgsql", "Pgvector", "AWSSDK"];
        return !adapters.Any(prefix => reference.Equals(prefix, StringComparison.OrdinalIgnoreCase)
            || reference.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase));
    }
}
