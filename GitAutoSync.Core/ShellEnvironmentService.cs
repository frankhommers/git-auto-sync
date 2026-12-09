using System.Diagnostics;

namespace GitAutoSync.Core;

public static class ShellEnvironmentService
{
  internal const string PathStartMarker = "__GITAUTOSYNC_PATH_START__";
  internal const string PathEndMarker = "__GITAUTOSYNC_PATH_END__";
  private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(5);

  public static async Task ResolveAsync(CancellationToken cancellationToken = default)
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    string shell = Environment.GetEnvironmentVariable("SHELL") ?? "/bin/zsh";

    try
    {
      ProcessStartInfo psi = new()
      {
        FileName = shell,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        RedirectStandardInput = true,
        UseShellExecute = false,
        CreateNoWindow = true,
      };
      psi.ArgumentList.Add("-li");
      psi.ArgumentList.Add("-c");
      psi.ArgumentList.Add($"printf '\\n{PathStartMarker}%s{PathEndMarker}\\n' \"$PATH\"");

      using Process? process = Process.Start(psi);
      if (process is null)
      {
        return;
      }

      // Close stdin immediately so interactive profile scripts cannot block waiting for input.
      process.StandardInput.Close();

      using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      timeoutCts.CancelAfter(ResolveTimeout);

      Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
      Task<string> stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

      try
      {
        await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
      }
      catch (OperationCanceledException)
      {
        TryKillProcess(process);
        return;
      }

      string output = await stdoutTask.ConfigureAwait(false);
      _ = await stderrTask.ConfigureAwait(false);

      if (process.ExitCode == 0)
      {
        string? path = ExtractPathFromOutput(output);
        if (!string.IsNullOrEmpty(path))
        {
          Environment.SetEnvironmentVariable("PATH", path);
        }
      }
    }
    catch
    {
      // Fall back to inherited PATH silently
    }
  }

  internal static string? ExtractPathFromOutput(string output)
  {
    if (string.IsNullOrEmpty(output))
    {
      return null;
    }

    int startIndex = output.LastIndexOf(PathStartMarker, StringComparison.Ordinal);
    if (startIndex < 0)
    {
      return null;
    }

    int valueStart = startIndex + PathStartMarker.Length;
    int endIndex = output.IndexOf(PathEndMarker, valueStart, StringComparison.Ordinal);
    if (endIndex < 0)
    {
      return null;
    }

    string path = output[valueStart..endIndex].Trim();
    return string.IsNullOrEmpty(path) ? null : path;
  }

  private static void TryKillProcess(Process process)
  {
    try
    {
      if (!process.HasExited)
      {
        process.Kill(entireProcessTree: true);
      }
    }
    catch
    {
      // Best-effort cleanup
    }
  }
}

