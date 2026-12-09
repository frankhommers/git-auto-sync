using System.Diagnostics;
using GitAutoSync.Core;
using GitAutoSync.Core.Config;
using Microsoft.Extensions.Logging.Abstractions;
using Notifs;

namespace GitAutoSync.Tests;

public class CoreUnitTests
{
    [Fact]
    public void FileUtils_IsDescendantOfDirectory_HandlesNestedExactAndSiblingPaths()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "gas-fileutils-" + Guid.NewGuid().ToString("N"));
        string gitDir = Path.Combine(tempRoot, ".git");
        string siblingDir = Path.Combine(tempRoot, ".git2");

        Assert.True(FileUtils.IsDescendantOfDirectory(gitDir, gitDir));
        Assert.True(FileUtils.IsDescendantOfDirectory(gitDir, Path.Combine(gitDir, "HEAD")));
        Assert.True(FileUtils.IsDescendantOfDirectory(gitDir, Path.Combine(gitDir, "objects", "pack", "tmp")));
        Assert.False(FileUtils.IsDescendantOfDirectory(gitDir, siblingDir));
        Assert.False(FileUtils.IsDescendantOfDirectory(gitDir, Path.Combine(siblingDir, "file.txt")));
        Assert.False(FileUtils.IsDescendantOfDirectory(gitDir, Path.Combine(tempRoot, "README.md")));
    }

    [Fact]
    public void FileUtils_GetExactPathName_DoesNotThrowForMissingFile()
    {
        string missingPath = Path.Combine(Path.GetTempPath(), "definitely-missing-" + Guid.NewGuid().ToString("N"), "file.txt");

        string result = FileUtils.GetExactPathName(missingPath);

        Assert.Equal(Path.GetFullPath(missingPath), result);
    }

    [Fact]
    public void RepoConfig_MatchesHost_SupportsEmptyExactCaseInsensitiveAndShortName()
    {
        RepoConfig emptyHosts = new() { Hosts = [] };
        Assert.True(emptyHosts.MatchesHost("any-host.local"));

        RepoConfig specificHosts = new() { Hosts = ["Franks-MBP16", "THERON"] };
        Assert.True(specificHosts.MatchesHost("Franks-MBP16"));
        Assert.True(specificHosts.MatchesHost("franks-mbp16"));
        Assert.True(specificHosts.MatchesHost("Franks-MBP16.local"));
        Assert.True(specificHosts.MatchesHost("theron.corp.example"));
        Assert.False(specificHosts.MatchesHost("other-machine"));
    }

    [Fact]
    public void ParseStatusOutput_HandlesCrlfLfIgnoredAndMalformedLines()
    {
        string output = " M file1.txt\r\n?? new file.md\n!! ignored.log\r\nA  added.cs\nbad\n";

        List<(string status, string filePath)> parsed = GitAutoSyncDirectoryWorker.ParseStatusOutput(output);

        Assert.Equal(3, parsed.Count);
        Assert.Equal((" M", "file1.txt"), parsed[0]);
        Assert.Equal(("??", "new file.md"), parsed[1]);
        Assert.Equal(("A ", "added.cs"), parsed[2]);
    }

    [Theory]
    [InlineData("2\t5\n", true, 2, 5)]
    [InlineData("0 0", true, 0, 0)]
    [InlineData("invalid", false, 0, 0)]
    [InlineData("", false, 0, 0)]
    public void TryParseAheadBehind_ParsesExpectedValues(string output, bool expectedOk, int expectedAhead, int expectedBehind)
    {
        bool ok = GitAutoSyncDirectoryWorker.TryParseAheadBehind(output, out int ahead, out int behind);

        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedAhead, ahead);
        Assert.Equal(expectedBehind, behind);
    }

    [Fact]
    public void BuildCommitMessage_HandlesEmptyAndSpecialCharacters()
    {
        Assert.Equal("Auto commit", GitAutoSyncDirectoryWorker.BuildCommitMessage([]));

        string message = GitAutoSyncDirectoryWorker.BuildCommitMessage(
        [
            (" M", "notes \"quoted\".md"),
            ("??", "folder/new file.txt"),
        ]);

        Assert.Equal("M notes \"quoted\".md, ?? folder/new file.txt", message);
    }

    [Fact]
    public void ShellEnvironmentService_ExtractPathFromOutput_IgnoresBannerNoise()
    {
        string noisyOutput =
            "Last login: Mon Jan 1\n" +
            "Welcome to zsh!\n" +
            $"{ShellEnvironmentService.PathStartMarker}/opt/homebrew/bin:/usr/local/bin:/usr/bin{ShellEnvironmentService.PathEndMarker}\n" +
            "Goodbye banner\n";

        string? path = ShellEnvironmentService.ExtractPathFromOutput(noisyOutput);

        Assert.Equal("/opt/homebrew/bin:/usr/local/bin:/usr/bin", path);
    }

    [Fact]
    public void ShellEnvironmentService_ExtractPathFromOutput_ReturnsNullWhenMarkersMissing()
    {
        Assert.Null(ShellEnvironmentService.ExtractPathFromOutput("/usr/bin:/bin"));
        Assert.Null(ShellEnvironmentService.ExtractPathFromOutput(""));
    }

    [Fact]
    public void StartupManager_CreateMacOSPlistContent_EscapesXmlSpecialCharacters()
    {
        string plist = StartupManager.CreateMacOSPlistContent(
            "/Applications/Git & Auto <Sync>.app/Contents/MacOS/GitAutoSync.GUI",
            "/Users/test/A&B/config.toml",
            "/Users/test/Logs/out.log",
            "/Users/test/Logs/err.log");

        Assert.Contains("Git &amp; Auto &lt;Sync&gt;.app", plist);
        Assert.Contains("/Users/test/A&amp;B/config.toml", plist);
        Assert.DoesNotContain("Git & Auto <Sync>", plist);
    }

    [Fact]
    public void StartupManager_WindowsStartupPaths_UseConsistentBatchExtension()
    {
        string batchPath = StartupManager.GetWindowsStartupBatchPath("/tmp/startup");
        string legacyPath = StartupManager.GetWindowsLegacyShortcutPath("/tmp/startup");

        Assert.EndsWith("GitAutoSync.bat", batchPath);
        Assert.EndsWith("GitAutoSync.lnk", legacyPath);
    }

    [Fact]
    public async Task GitAutoSyncDirectoryWorker_CommitsAndPushesChangesToLocalBareRemote()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "gas-e2e-" + Guid.NewGuid().ToString("N"));
        string remoteDir = Path.Combine(tempRoot, "remote.git");
        string localDir = Path.Combine(tempRoot, "local");
        Directory.CreateDirectory(remoteDir);
        Directory.CreateDirectory(localDir);

        try
        {
            RunGit(remoteDir, "init", "--bare");
            RunGit(tempRoot, "clone", remoteDir, localDir);
            RunGit(localDir, "config", "user.email", "test@example.com");
            RunGit(localDir, "config", "user.name", "Test User");

            // Initial commit so branch and upstream tracking exist
            File.WriteAllText(Path.Combine(localDir, "init.txt"), "initial");
            RunGit(localDir, "add", "--all");
            RunGit(localDir, "commit", "-m", "initial commit");
            RunGit(localDir, "push", "-u", "origin", "HEAD");

            NotificationOptions noNotifs = new() { Mode = NotificationMode.Off };
            using GitAutoSyncDirectoryWorker worker = new(
                NullLogger<GitAutoSyncDirectoryWorker>.Instance,
                "test-sync",
                localDir,
                noNotifs,
                debounceDelay: TimeSpan.FromMinutes(10),
                periodicInterval: TimeSpan.FromMinutes(10));

            // Create file with spaces and quotes to verify safe argument passing
            string fileName = "note with spaces.txt";
            File.WriteAllText(Path.Combine(localDir, fileName), "hello world");

            await worker.TriggerSyncAsync();

            // Verify remote received the commit
            string remoteLog = RunGit(remoteDir, "log", "--oneline", "-n", "1");
            Assert.Contains("note with spaces.txt", remoteLog);

            // Verify working tree is clean
            string status = RunGit(localDir, "status", "--porcelain");
            Assert.True(string.IsNullOrWhiteSpace(status));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
                catch
                {
                    // Best effort cleanup
                }
            }
        }
    }

    private static string RunGit(string workingDirectory, params string[] args)
    {
        ProcessStartInfo psi = new("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git");
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(" ", args)} failed ({process.ExitCode}): {stderr}");
        }

        return stdout;
    }
}
