using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using StatementDownloader.Core;

namespace StatementDownloader.Actions;

/// <summary>
/// Runs the configured categorizer command (functional spec §7.1): the request JSON goes to its
/// standard input, the response JSON comes from its standard output. No shell is involved, it
/// runs in an empty folder of its own, and it's stopped when it takes longer than its timeout.
/// </summary>
public sealed class CommandCategorizer(CategorizeConfig settings, string workingDirectory, ILogger log) : ICategorizer
{
    public async Task<CategorizerResponse> SuggestAsync(CategorizerRequest request, CancellationToken ct = default)
    {
        Directory.CreateDirectory(workingDirectory);
        var psi = new ProcessStartInfo(settings.Command)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workingDirectory,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in settings.Args) psi.ArgumentList.Add(a);

        Process p;
        try { p = Process.Start(psi) ?? throw new CategorizerException($"Couldn't start {settings.Command}."); }
        catch (System.ComponentModel.Win32Exception ex) { throw new CategorizerException($"Couldn't start {settings.Command}: {ex.Message}"); }
        using (p)
        {
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(settings.TimeoutMinutes));
            try
            {
                await p.StandardInput.WriteAsync(JsonSerializer.Serialize(request, JsonFile.Options).AsMemory(), timeout.Token);
                p.StandardInput.Close();
                await p.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw new CategorizerException($"It took longer than {settings.TimeoutMinutes:0.#} minute(s) and was stopped.");
            }
            catch (IOException) when (p.HasExited) { /* it exited without reading its input: reported below */ }

            var err = await stderr;
            if (err.Length > 0) log.LogInformation("Categorizer said: {Stderr}", err.Length > 2048 ? err[..2048] : err);
            if (p.ExitCode != 0)
            {
                var first = err.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
                throw new CategorizerException($"It exited with {p.ExitCode}{(first is null ? "." : $": {first}")}");
            }
            var output = (await stdout).Trim();
            try
            {
                return JsonSerializer.Deserialize<CategorizerResponse>(output, JsonFile.Options)
                       ?? throw new CategorizerException("It printed nothing.");
            }
            catch (JsonException)
            {
                throw new CategorizerException($"Its output isn't a response: {(output.Length > 120 ? output[..120] + "…" : output)}");
            }
        }
    }
}
