using System.Diagnostics;
using System.Text.Json;
using Cohesive.Cli;

namespace Cohesive.Sdk.Cli;

/// <summary>Build a trusted project, then run its opted-in check branch in its own dependency context.</summary>
internal static class ProjectCheck
{
    public static async Task<int> RunAsync(string project, CommandIo io, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var properties = Path.GetTempFileName();
        try
        {
            var file = new FileInfo(project);
            if (!file.Exists || file.Extension != ".csproj")
                return Error("check.project", "Specify a restored .csproj with --project.");
            var build = await Execute(file.DirectoryName!, ["build", file.FullName, "--no-restore", "--nologo", "-v:q", "-target:Build",
                "-getProperty:TargetPath,CohesiveCheck", "-getResultOutputFile:" + properties], deadline.Token);
            if (build.Exit != 0)
                return Error("check.build", build.FirstError ?? "Run dotnet build --no-restore for details.", 1);

            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(properties, deadline.Token));
            var values = document.RootElement.GetProperty("Properties");
            if (values.GetProperty("CohesiveCheck").GetString() != "true")
                return Error("check.unsupported", "Add a preflight branch before enabling <CohesiveCheck>true</CohesiveCheck>.");
            var target = values.GetProperty("TargetPath").GetString();
            if (target is null || !File.Exists(target))
                return Error("check.target", "The build did not produce an executable assembly.");

            var app = await Execute(file.DirectoryName!, [target, ApplicationPreflight.Argument], deadline.Token);
            var checks = app.Report is null ? null :
                JsonSerializer.Deserialize<PreflightResult[]>(app.Report, JsonSerializerOptions.Web);
            if (checks is not { Length: > 0 } || checks.Any(x => x is null || string.IsNullOrWhiteSpace(x.Name)
                || x.Status is not ("passed" or "failed" or "skipped")) ||
                checks.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != checks.Length ||
                app.Exit != (checks.All(x => x.Status == "passed") ? 0 : 1))
                return Error("check.protocol", "Expected one complete application report and a matching exit code.");
            io.WriteLine(JsonSerializer.Serialize(new { build = "passed", checks }, JsonSerializerOptions.Web));
            return app.Exit;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return Error("check.timeout", "Build and application checks exceeded two minutes.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception
            or ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException)
        {
            return Error("check.invocation", $"Cannot run preflight ({ex.GetType().Name}). Check the project and SDK.");
        }
        finally { File.Delete(properties); }

        int Error(string code, string message, int exit = 2)
        {
            io.WriteLine(JsonSerializer.Serialize(new { code, message, checks = "skipped" }));
            return exit;
        }
    }

    // Keep application logs and environment details out of the machine-readable report.
    static async Task<(int Exit, string? Report, string? FirstError)> Execute(
        string directory, string[] arguments, CancellationToken token)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start dotnet.");
        var stdout = Read(process.StandardOutput);
        var stderr = Read(process.StandardError);
        try
        {
            await process.WaitForExitAsync(token);
            await Task.WhenAll(stdout, stderr);
            return (process.ExitCode, stdout.Result.Report, stdout.Result.Error ?? stderr.Result.Error);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }

        async Task<(string? Report, string? Error)> Read(StreamReader reader)
        {
            string? report = null;
            string? error = null;
            while (await reader.ReadLineAsync(token) is { } line)
            {
                if (line.StartsWith(ApplicationPreflight.ReportPrefix, StringComparison.Ordinal))
                    report = report is null ? line[ApplicationPreflight.ReportPrefix.Length..] : "";
                if (error is null && line.Contains("error ", StringComparison.OrdinalIgnoreCase))
                    error = line[..Math.Min(line.Length, 600)];
            }
            return (report, error);
        }
    }
}
