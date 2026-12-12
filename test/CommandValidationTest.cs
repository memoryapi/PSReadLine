using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.PowerShell;
using Xunit;

namespace Test
{
    public class CommandValidationTest
    {
        [Fact]
        public void IsFileSystemPathCommand_ClassifiesPathsVsCommands()
        {
            Assert.True(CommandValidator.IsFileSystemPathCommand(@".\build.ps1"));
            Assert.True(CommandValidator.IsFileSystemPathCommand("./build.ps1"));
            Assert.True(CommandValidator.IsFileSystemPathCommand(@"..\tool.exe"));
            Assert.True(CommandValidator.IsFileSystemPathCommand("../tool"));
            Assert.True(CommandValidator.IsFileSystemPathCommand("~/bin/run"));
            Assert.True(CommandValidator.IsFileSystemPathCommand(@"~\bin\run.cmd"));
            Assert.True(CommandValidator.IsFileSystemPathCommand(@"C:\tools\app.exe"));
            Assert.True(CommandValidator.IsFileSystemPathCommand("/usr/bin/env"));

            Assert.False(CommandValidator.IsFileSystemPathCommand("git"));
            Assert.False(CommandValidator.IsFileSystemPathCommand("Get-ChildItem"));
            Assert.False(CommandValidator.IsFileSystemPathCommand(@"Microsoft.PowerShell.Utility\Write-Host"));
            Assert.False(CommandValidator.IsFileSystemPathCommand(".."));
            Assert.False(CommandValidator.IsFileSystemPathCommand(""));
        }

        [Fact]
        public void RelativePaths_AreNotCachedGloballyAcrossDirectories()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "psrl-cmdval-" + Guid.NewGuid().ToString("N"));
            string dirA = Path.Combine(tempRoot, "dirA");
            string dirB = Path.Combine(tempRoot, "dirB");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);

            try
            {
                File.WriteAllText(Path.Combine(dirA, "build.ps1"), "# test");

                long now = DateTime.UtcNow.Ticks;
                var validator = new CommandValidator(signalRender: null, clockTicks: () => now);

                Assert.True(validator.IsValidFileSystemPath(@".\build.ps1", dirA, now));
                Assert.False(validator.IsValidFileSystemPath(@".\build.ps1", dirB, now));

                // Path-qualified lookups must never pollute the global command cache.
                Assert.Equal(0, validator.CommandCacheCount);

                // Creating the file in dirB and starting a new prompt must see it immediately.
                File.WriteAllText(Path.Combine(dirB, "build.ps1"), "# test");
                validator.OnNewPrompt();
                Assert.Equal(0, validator.PathCacheCount);
                Assert.True(validator.IsValidFileSystemPath(@".\build.ps1", dirB, now));
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
        }

        [Fact]
        public void PathIndex_ScansAndRefreshesWhenPathMutates()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "psrl-pathidx-" + Guid.NewGuid().ToString("N"));
            string dir1 = Path.Combine(tempRoot, "bin1");
            string dir2 = Path.Combine(tempRoot, "bin2");
            Directory.CreateDirectory(dir1);
            Directory.CreateDirectory(dir2);

            try
            {
                string ext = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? ".exe" : "";
                File.WriteAllText(Path.Combine(dir1, "mytool1" + ext), "");
                File.WriteAllText(Path.Combine(dir1, "myscript.ps1"), "");
                File.WriteAllText(Path.Combine(dir1, "readme.txt"), "");
                File.WriteAllText(Path.Combine(dir2, "mytool2" + ext), "");

                string currentPath = dir1;
                var updated = new ManualResetEventSlim(false);
                var validator = new CommandValidator(
                    signalRender: () => updated.Set(),
                    getPathEnv: () => currentPath,
                    getPathExtEnv: () => ".EXE;.CMD;.BAT");

                validator.EnsurePathIndexUpToDate();
                Assert.True(updated.Wait(TimeSpan.FromSeconds(5)));

                var scan1 = CommandValidator.ScanPathDirectories(dir1, ".EXE;.CMD;.BAT");
                Assert.Contains("mytool1", scan1);
                Assert.Contains("myscript", scan1);
                Assert.Contains("myscript.ps1", scan1);
                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    Assert.DoesNotContain("readme.txt", scan1);
                    Assert.DoesNotContain("readme", scan1);
                }

                // Mutate PATH (e.g. Import-VsVars) and verify refresh triggers signalRender.
                updated.Reset();
                currentPath = dir1 + Path.PathSeparator + dir2;
                validator.EnsurePathIndexUpToDate();
                Assert.True(updated.Wait(TimeSpan.FromSeconds(5)));
                Assert.True(validator.ProcessPending(resolver: null));

                var scan2 = CommandValidator.ScanPathDirectories(currentPath, ".EXE;.CMD;.BAT");
                Assert.Contains("mytool1", scan2);
                Assert.Contains("mytool2", scan2);
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
        }

        [Fact]
        public void CommandCache_IsBoundedAndRespectsTtlAndPromptInvalidation()
        {
            long now = DateTime.UtcNow.Ticks;
            var validator = new CommandValidator(signalRender: null, clockTicks: () => now);

            // Insert more than MaxCommandCacheEntries to verify bounded eviction.
            for (int i = 0; i < CommandValidator.MaxCommandCacheEntries + 200; i++)
            {
                now += TimeSpan.FromMilliseconds(1).Ticks;
                validator.SetCommandCacheEntry($"cmd-{i}", isValid: true, now);
            }

            Assert.True(validator.CommandCacheCount <= CommandValidator.MaxCommandCacheEntries);

            // Add a positive and a negative entry.
            validator.SetCommandCacheEntry("hot-cmd", isValid: true, now);
            validator.SetCommandCacheEntry("missing-cmd", isValid: false, now);

            Assert.True(validator.TryGetCachedCommand("hot-cmd", now, out bool hotValid) && hotValid);
            Assert.True(validator.TryGetCachedCommand("missing-cmd", now, out bool missingValid) && !missingValid);

            // OnNewPrompt clears negative entries immediately while keeping fresh positive entries warm.
            validator.OnNewPrompt();
            Assert.True(validator.TryGetCachedCommand("hot-cmd", now, out hotValid) && hotValid);
            Assert.False(validator.TryGetCachedCommand("missing-cmd", now, out _));

            // Advancing clock past PositiveCacheTtl expires hot-cmd as well.
            now += CommandValidator.PositiveCacheTtl.Ticks + 1;
            Assert.False(validator.TryGetCachedCommand("hot-cmd", now, out _));
        }

        [Fact]
        public void IsCommandValid_WithoutEngineIntrinsics_ReturnsTrue()
        {
            var validator = new CommandValidator(signalRender: null);
            Assert.True(validator.IsCommandValid(token: null, engineIntrinsics: null, ast: null, unresolvedCouldSucceed: null));
        }

        [Fact]
        public void EndToEnd_WithRealEngineIntrinsics_ValidatesDebouncesAndInvalidates()
        {
            using var ps = System.Management.Automation.PowerShell.Create();
            var engineIntrinsics = ps.AddScript("$ExecutionContext").Invoke<System.Management.Automation.EngineIntrinsics>()[0];

            var renderSignaled = new ManualResetEventSlim(false);
            var validator = new CommandValidator(
                signalRender: () => renderSignaled.Set(),
                getPathEnv: () => string.Empty,
                getPathExtEnv: () => ".EXE",
                debounceMs: 20);

            // 1. Dynamic command tokens ("$tool" or $cmd) are never marked invalid.
            var astDyn = System.Management.Automation.Language.Parser.ParseInput("\"$tool\" arg", out var dynTokens, out _);
            Assert.True(validator.IsCommandValid(dynTokens[0], engineIntrinsics, astDyn, null));

            // 2. Built-in cmdlet (Write-Host) starts as pending, debounce signals render, ProcessPending resolves on-thread.
            var astValid = System.Management.Automation.Language.Parser.ParseInput("Write-Host hi", out var validTokens, out _);
            Assert.False(validator.IsCommandValid(validTokens[0], engineIntrinsics, astValid, null));
            Assert.Equal(1, validator.PendingCommandCount);
            Assert.True(renderSignaled.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(validator.ProcessPending(engineIntrinsics));
            Assert.Equal(0, validator.PendingCommandCount);
            Assert.True(validator.IsCommandValid(validTokens[0], engineIntrinsics, astValid, null));

            // 3. Unknown command caches negative and does not force a re-render.
            renderSignaled.Reset();
            var astCustom = System.Management.Automation.Language.Parser.ParseInput("Invoke-PsrlTestBrandNewCmd", out var customTokens, out _);
            Assert.False(validator.IsCommandValid(customTokens[0], engineIntrinsics, astCustom, null));
            Assert.True(renderSignaled.Wait(TimeSpan.FromSeconds(2)));
            Assert.False(validator.ProcessPending(engineIntrinsics));
            Assert.False(validator.IsCommandValid(customTokens[0], engineIntrinsics, astCustom, null));

            // 4. Define the function in the session; OnNewPrompt clears negative cache so it becomes valid.
            ps.Commands.Clear();
            ps.AddScript("function Invoke-PsrlTestBrandNewCmd { 'ok' }").Invoke();
            validator.OnNewPrompt();

            renderSignaled.Reset();
            Assert.False(validator.IsCommandValid(customTokens[0], engineIntrinsics, astCustom, null));
            Assert.True(renderSignaled.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(validator.ProcessPending(engineIntrinsics));
            Assert.True(validator.IsCommandValid(customTokens[0], engineIntrinsics, astCustom, null));

            // 5. Module-qualified command resolves without auto-discovery.
            renderSignaled.Reset();
            var astMod = System.Management.Automation.Language.Parser.ParseInput(@"Microsoft.PowerShell.Utility\Write-Host hi", out var modTokens, out _);
            Assert.False(validator.IsCommandValid(modTokens[0], engineIntrinsics, astMod, null));
            Assert.True(renderSignaled.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(validator.ProcessPending(engineIntrinsics));
            Assert.True(validator.IsCommandValid(modTokens[0], engineIntrinsics, astMod, null));
        }

        [Fact]
        public void IsPathCandidateText_FiltersOutUrlsUncWildcardsAndFlags()
        {
            Assert.True(CommandValidator.IsPathCandidateText("README.md"));
            Assert.True(CommandValidator.IsPathCandidateText(".."));
            Assert.True(CommandValidator.IsPathCandidateText("~"));
            Assert.True(CommandValidator.IsPathCandidateText("~/Documents"));
            Assert.True(CommandValidator.IsPathCandidateText(@".\build.ps1"));
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Assert.True(CommandValidator.IsPathCandidateText(@"C:\Users"));
            }

            Assert.False(CommandValidator.IsPathCandidateText(""));
            Assert.False(CommandValidator.IsPathCandidateText("-Force"));
            Assert.False(CommandValidator.IsPathCandidateText("--porcelain"));
            Assert.False(CommandValidator.IsPathCandidateText("*.ps1"));
            Assert.False(CommandValidator.IsPathCandidateText("file?.txt"));
            Assert.False(CommandValidator.IsPathCandidateText("https://example.com/path"));
            Assert.False(CommandValidator.IsPathCandidateText(@"HKLM:\Software"));
            Assert.False(CommandValidator.IsPathCandidateText(@"\\unreachable-server\share"));
            Assert.False(CommandValidator.IsPathCandidateText("//unreachable-server/share"));
        }

        [Fact]
        public void IsExistingPath_ValidatesFilesDirsQuotedPathsAndClearsOnNewPrompt()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "psrl-existpath-" + Guid.NewGuid().ToString("N"));
            string subDir = Path.Combine(tempRoot, "my folder");
            Directory.CreateDirectory(subDir);
            string filePath = Path.Combine(tempRoot, "notes.txt");
            File.WriteAllText(filePath, "hello");

            try
            {
                using var ps = System.Management.Automation.PowerShell.Create();
                ps.AddScript($"Set-Location -LiteralPath '{tempRoot.Replace("'", "''")}'").Invoke();
                ps.Commands.Clear();
                var engineIntrinsics = ps.AddScript("$ExecutionContext").Invoke<System.Management.Automation.EngineIntrinsics>()[0];

                var validator = new CommandValidator(signalRender: null);

                // Unquoted existing file, existing dir, quoted dir with spaces, missing arg, dynamic string
                System.Management.Automation.Language.Parser.ParseInput(
                    "cat notes.txt 'my folder' \"my folder\" \"$dyn\" nonexistent.txt ..",
                    out var tokens,
                    out _);

                Assert.True(validator.IsExistingPath(tokens[1], engineIntrinsics));   // notes.txt
                Assert.True(validator.IsExistingPath(tokens[2], engineIntrinsics));   // 'my folder'
                Assert.True(validator.IsExistingPath(tokens[3], engineIntrinsics));   // "my folder"
                Assert.False(validator.IsExistingPath(tokens[4], engineIntrinsics));  // "$dyn" (nested variable)
                Assert.False(validator.IsExistingPath(tokens[5], engineIntrinsics));  // nonexistent.txt
                Assert.True(validator.IsExistingPath(tokens[6], engineIntrinsics));   // ..

                // Create nonexistent.txt, start new prompt -> cache cleared and now detected immediately
                File.WriteAllText(Path.Combine(tempRoot, "nonexistent.txt"), "now exists");
                validator.OnNewPrompt();
                Assert.Equal(0, validator.ExistingPathCacheCount);
                Assert.True(validator.IsExistingPath(tokens[5], engineIntrinsics));

                // Wildcard-escaped cmdlet paths (`[brackets`] and back``tick.txt) also underline as valid
                Directory.CreateDirectory(Path.Combine(tempRoot, "[brackets]"));
                File.WriteAllText(Path.Combine(tempRoot, "back`tick.txt"), "bt");
                validator.OnNewPrompt();
                System.Management.Automation.Language.Parser.ParseInput(
                    "Get-Item '`[brackets`]' 'back``tick.txt'",
                    out var escapedTokens,
                    out _);
                Assert.True(validator.IsExistingPath(escapedTokens[1], engineIntrinsics));
                Assert.True(validator.IsExistingPath(escapedTokens[2], engineIntrinsics));
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
        }
    }
}
