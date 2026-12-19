/********************************************************************++
Copyright (c) Microsoft Corporation.  All rights reserved.
--********************************************************************/

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Runtime.InteropServices;
using System.Threading;

namespace Microsoft.PowerShell
{
    internal sealed class CommandValidator
    {
        internal const int MaxCommandCacheEntries = 512;
        internal const int MaxPathCacheEntries = 128;
        internal const int MaxExistingPathCacheEntries = 256;
        internal const int MaxPendingCommands = 32;
        internal const int DefaultDebounceMilliseconds = 40;
        internal static readonly TimeSpan PositiveCacheTtl = TimeSpan.FromSeconds(15);
        internal static readonly TimeSpan NegativeCacheTtl = TimeSpan.FromSeconds(5);
        internal static readonly TimeSpan PathCacheTtl = TimeSpan.FromSeconds(2);

        private const CommandTypes InMemoryCommandTypes =
            CommandTypes.Alias | CommandTypes.Function | CommandTypes.Filter | CommandTypes.Cmdlet;

        private struct CacheEntry
        {
            public bool IsValid;
            public long ExpiresAtTicks;
        }

        private readonly Dictionary<string, CacheEntry> _psCommandCache =
            new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, CacheEntry> _pathLookupCache =
            new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, CacheEntry> _existingPathCache =
            new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);

        private static readonly char[] s_invalidOrWildcardPathChars = { '*', '?', '<', '>', '"', '|', '\0', '\r', '\n' };
        private static readonly char[] s_wildcardChars = { '*', '?' };

        private readonly HashSet<string> _pendingCommands =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private readonly object _pathSync = new object();
        private volatile HashSet<string> _pathCommands;
        private volatile CanonicalCommandIndex _pathCommandIndex;
        private volatile string _indexedPathKey;
        private bool _pathScanInProgress;
        private int _pathIndexUpdated;

        private readonly object _moduleSync = new object();
        private volatile HashSet<string> _moduleCommands;
        private volatile CanonicalCommandIndex _moduleCommandIndex;
        private volatile string _indexedModulePathKey;
        private bool _moduleScanInProgress;
        private int _moduleIndexUpdated;

        private CanonicalCommandIndex _sessionCommandIndex;
        private long _sessionCommandIndexExpiresAtTicks;
        private static readonly TimeSpan SessionCommandIndexTtl = TimeSpan.FromSeconds(15);

        private const long MaxPsm1AstScanBytes = 256 * 1024;

        private readonly Timer _debounceTimer;
        private readonly Action _signalRender;
        private readonly Func<long> _clockTicks;
        private readonly Func<string> _getPathEnv;
        private readonly Func<string> _getPathExtEnv;
        private readonly Func<string> _getModulePathEnv;
        private readonly int _debounceMs;

        internal CommandValidator(
            Action signalRender,
            Func<long> clockTicks = null,
            Func<string> getPathEnv = null,
            Func<string> getPathExtEnv = null,
            int debounceMs = DefaultDebounceMilliseconds,
            Func<string> getModulePathEnv = null)
        {
            _signalRender = signalRender;
            _clockTicks = clockTicks ?? (() => DateTime.UtcNow.Ticks);
            _getPathEnv = getPathEnv ?? (() => Environment.GetEnvironmentVariable("PATH"));
            _getPathExtEnv = getPathExtEnv ?? (() => Environment.GetEnvironmentVariable("PATHEXT"));
            _getModulePathEnv = getModulePathEnv ?? (() => Environment.GetEnvironmentVariable("PSModulePath"));
            _debounceMs = debounceMs;
            _debounceTimer = new Timer(_ => _signalRender?.Invoke(), null, Timeout.Infinite, Timeout.Infinite);
        }

        internal int CommandCacheCount => _psCommandCache.Count;
        internal int PathCacheCount => _pathLookupCache.Count;
        internal int ExistingPathCacheCount => _existingPathCache.Count;
        internal int PendingCommandCount => _pendingCommands.Count;
        internal bool AreIndexesReady => _pathCommandIndex != null && _moduleCommandIndex != null;

        internal bool IsKnownCommandFast(string commandName, EngineIntrinsics engineIntrinsics)
        {
            if (string.IsNullOrEmpty(commandName))
            {
                return true;
            }

            EnsureSessionCommandIndex(engineIntrinsics);

            if (_sessionCommandIndex != null && _sessionCommandIndex.TryGetExact(commandName, out _))
            {
                return true;
            }

            if (_moduleCommandIndex != null && _moduleCommandIndex.TryGetExact(commandName, out _))
            {
                return true;
            }

            if (_pathCommandIndex != null && _pathCommandIndex.TryGetExact(commandName, out _))
            {
                return true;
            }

            if (_psCommandCache.TryGetValue(commandName, out var entry) && _clockTicks() < entry.ExpiresAtTicks)
            {
                return entry.IsValid;
            }

            return false;
        }

        internal void OnNewPrompt()
        {
            ResetTransientState();
            EnsurePathIndexUpToDate();
            EnsureModuleIndexUpToDate();
        }

        internal void OnAcceptLine()
        {
            ResetTransientState();
        }

        private void ResetTransientState()
        {
            _debounceTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _pendingCommands.Clear();
            _pathLookupCache.Clear();
            _existingPathCache.Clear();

            // Clear negative entries so newly defined functions, aliases, or imported modules
            // are recognized immediately on the next prompt, while keeping hot positive entries
            // warm until their TTL expires.
            if (_psCommandCache.Count > 0)
            {
                List<string> toRemove = null;
                long now = _clockTicks();
                foreach (var kvp in _psCommandCache)
                {
                    if (!kvp.Value.IsValid || now >= kvp.Value.ExpiresAtTicks)
                    {
                        toRemove ??= new List<string>();
                        toRemove.Add(kvp.Key);
                    }
                }

                if (toRemove != null)
                {
                    for (int i = 0; i < toRemove.Count; i++)
                    {
                        _psCommandCache.Remove(toRemove[i]);
                    }
                }
            }
        }

        internal void EnsurePathIndexUpToDate()
        {
            string currentPath = _getPathEnv() ?? string.Empty;
            string currentPathExt = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? (_getPathExtEnv() ?? ".COM;.EXE;.BAT;.CMD")
                : string.Empty;
            string key = currentPath + "\0" + currentPathExt;

            if (string.Equals(_indexedPathKey, key, StringComparison.Ordinal))
            {
                return;
            }

            lock (_pathSync)
            {
                if (string.Equals(_indexedPathKey, key, StringComparison.Ordinal) || _pathScanInProgress)
                {
                    return;
                }

                _pathScanInProgress = true;
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var scanned = ScanPathDirectories(currentPath, currentPathExt);
                    _pathCommands = scanned;
                    _pathCommandIndex = CanonicalCommandIndex.Create(scanned);
                    _indexedPathKey = key;
                    Interlocked.Exchange(ref _pathIndexUpdated, 1);
                    _signalRender?.Invoke();
                }
                catch
                {
                    // Never allow background PATH indexing errors to crash the process.
                }
                finally
                {
                    lock (_pathSync)
                    {
                        _pathScanInProgress = false;
                    }
                }
            });
        }

        internal static HashSet<string> ScanPathDirectories(string pathEnv, string pathExtEnv)
        {
            var commands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(pathEnv))
            {
                return commands;
            }

            bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            HashSet<string> extensions = null;
            if (isWindows)
            {
                extensions = ParseWindowsExtensions(pathExtEnv);
            }

            var seenDirs = new HashSet<string>(
                isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            foreach (var rawDir in pathEnv.Split(Path.PathSeparator))
            {
                var dir = rawDir.Trim().Trim('"');
                if (string.IsNullOrEmpty(dir) || !seenDirs.Add(dir))
                {
                    continue;
                }

                try
                {
                    if (!Directory.Exists(dir))
                    {
                        continue;
                    }

                    foreach (var filePath in Directory.EnumerateFiles(dir))
                    {
                        string fileName = Path.GetFileName(filePath);
                        if (string.IsNullOrEmpty(fileName))
                        {
                            continue;
                        }

                        if (isWindows)
                        {
                            string ext = Path.GetExtension(fileName);
                            if (extensions.Contains(ext))
                            {
                                commands.Add(fileName);
                                string baseName = Path.GetFileNameWithoutExtension(fileName);
                                if (!string.IsNullOrEmpty(baseName))
                                {
                                    commands.Add(baseName);
                                }
                            }
                        }
                        else
                        {
                            commands.Add(fileName);
                        }
                    }
                }
                catch
                {
                    // Skip unreadable/inaccessible PATH directories.
                }
            }

            return commands;
        }

        internal void EnsureModuleIndexUpToDate()
        {
            string currentModulePath = _getModulePathEnv() ?? string.Empty;
            if (string.Equals(_indexedModulePathKey, currentModulePath, StringComparison.Ordinal))
            {
                return;
            }

            lock (_moduleSync)
            {
                if (string.Equals(_indexedModulePathKey, currentModulePath, StringComparison.Ordinal) || _moduleScanInProgress)
                {
                    return;
                }

                _moduleScanInProgress = true;
            }

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var scanned = ScanPSModulePathManifests(currentModulePath);
                    _moduleCommands = scanned;
                    _moduleCommandIndex = CanonicalCommandIndex.Create(scanned);
                    _indexedModulePathKey = currentModulePath;
                    Interlocked.Exchange(ref _moduleIndexUpdated, 1);
                    _signalRender?.Invoke();
                }
                catch
                {
                    // Never allow background module manifest indexing errors to crash the process.
                }
                finally
                {
                    lock (_moduleSync)
                    {
                        _moduleScanInProgress = false;
                    }
                }
            });
        }

        /// <summary>
        /// Scans PowerShell module manifests (<c>.psd1</c>) and <c>.psm1</c> script modules on
        /// <c>PSModulePath</c> using the thread-safe PowerShell AST parser (no runspace access or
        /// module loading) so auto-loadable module functions, cmdlets, and aliases highlight valid
        /// immediately before first invocation.
        /// </summary>
        internal static HashSet<string> ScanPSModulePathManifests(string psModulePathEnv)
        {
            var commands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(psModulePathEnv))
            {
                return commands;
            }

            bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            var seenRoots = new HashSet<string>(
                isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            foreach (var rawRoot in psModulePathEnv.Split(Path.PathSeparator))
            {
                var root = rawRoot.Trim().Trim('"');
                if (string.IsNullOrEmpty(root) || !seenRoots.Add(root))
                {
                    continue;
                }

                try
                {
                    if (!Directory.Exists(root))
                    {
                        continue;
                    }

                    foreach (var modDir in Directory.EnumerateDirectories(root))
                    {
                        string modName = Path.GetFileName(modDir);
                        if (string.IsNullOrEmpty(modName))
                        {
                            continue;
                        }

                        try
                        {
                            string directPsd = Path.Combine(modDir, modName + ".psd1");
                            if (File.Exists(directPsd))
                            {
                                IndexModuleManifest(directPsd, modDir, modName, commands);
                                continue;
                            }

                            bool foundVersionedManifest = false;
                            foreach (var subDir in Directory.EnumerateDirectories(modDir))
                            {
                                string versionedPsd = Path.Combine(subDir, modName + ".psd1");
                                if (File.Exists(versionedPsd))
                                {
                                    foundVersionedManifest = true;
                                    IndexModuleManifest(versionedPsd, subDir, modName, commands);
                                }
                            }

                            if (!foundVersionedManifest)
                            {
                                string directPsm1 = Path.Combine(modDir, modName + ".psm1");
                                if (File.Exists(directPsm1))
                                {
                                    IndexPsm1Functions(directPsm1, modName, commands);
                                }
                            }
                        }
                        catch
                        {
                            // Skip unreadable/malformed module directories.
                        }
                    }
                }
                catch
                {
                    // Skip unreadable PSModulePath roots.
                }
            }

            return commands;
        }

        private static void IndexModuleManifest(string psdPath, string moduleBaseDir, string moduleName, HashSet<string> commands)
        {
            try
            {
                var ast = Parser.ParseFile(psdPath, out _, out _);
                if (ast == null)
                {
                    return;
                }

                var hashtable = ast.Find(static n => n is HashtableAst, searchNestedScriptBlocks: false) as HashtableAst;
                if (hashtable == null)
                {
                    return;
                }

                bool hasWildcardFunctionExport = false;
                string rootModuleRelative = null;

                foreach (var kv in hashtable.KeyValuePairs)
                {
                    string key = kv.Item1 is StringConstantExpressionAst keyStr
                        ? keyStr.Value
                        : kv.Item1.Extent.Text.Trim('\'', '"');

                    if (string.Equals(key, "RootModule", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(key, "ModuleToProcess", StringComparison.OrdinalIgnoreCase))
                    {
                        if (kv.Item2 is PipelineAst pipe &&
                            pipe.GetPureExpression() is StringConstantExpressionAst rmStr &&
                            !string.IsNullOrWhiteSpace(rmStr.Value))
                        {
                            rootModuleRelative = rmStr.Value;
                        }
                        continue;
                    }

                    bool isFunctionExport = string.Equals(key, "FunctionsToExport", StringComparison.OrdinalIgnoreCase);
                    bool isCmdletExport = !isFunctionExport && string.Equals(key, "CmdletsToExport", StringComparison.OrdinalIgnoreCase);
                    bool isAliasExport = !isFunctionExport && !isCmdletExport && string.Equals(key, "AliasesToExport", StringComparison.OrdinalIgnoreCase);

                    if (!isFunctionExport && !isCmdletExport && !isAliasExport)
                    {
                        continue;
                    }

                    foreach (var node in kv.Item2.FindAll(static n => n is StringConstantExpressionAst, searchNestedScriptBlocks: true))
                    {
                        string val = ((StringConstantExpressionAst)node).Value;
                        if (string.IsNullOrWhiteSpace(val))
                        {
                            continue;
                        }

                        if (val.IndexOfAny(s_wildcardChars) >= 0)
                        {
                            if (isFunctionExport)
                            {
                                hasWildcardFunctionExport = true;
                            }
                            continue;
                        }

                        AddModuleCommand(commands, moduleName, val);
                    }
                }

                if (hasWildcardFunctionExport)
                {
                    string psm1Path = null;
                    if (!string.IsNullOrEmpty(rootModuleRelative) &&
                        rootModuleRelative.EndsWith(".psm1", StringComparison.OrdinalIgnoreCase))
                    {
                        psm1Path = Path.Combine(moduleBaseDir, rootModuleRelative);
                    }
                    else
                    {
                        psm1Path = Path.Combine(moduleBaseDir, moduleName + ".psm1");
                    }

                    if (!string.IsNullOrEmpty(psm1Path) && File.Exists(psm1Path))
                    {
                        IndexPsm1Functions(psm1Path, moduleName, commands);
                    }
                }
            }
            catch
            {
                // Ignore malformed manifest files.
            }
        }

        private static void IndexPsm1Functions(string psm1Path, string moduleName, HashSet<string> commands)
        {
            try
            {
                var info = new FileInfo(psm1Path);
                if (!info.Exists || info.Length > MaxPsm1AstScanBytes)
                {
                    return;
                }

                var ast = Parser.ParseFile(psm1Path, out _, out _);
                if (ast == null)
                {
                    return;
                }

                foreach (var node in ast.FindAll(static n => n is FunctionDefinitionAst, searchNestedScriptBlocks: false))
                {
                    var fn = (FunctionDefinitionAst)node;
                    if (!string.IsNullOrWhiteSpace(fn.Name))
                    {
                        AddModuleCommand(commands, moduleName, fn.Name);
                    }
                }
            }
            catch
            {
                // Ignore unreadable or malformed script modules.
            }
        }

        private static void AddModuleCommand(HashSet<string> commands, string moduleName, string commandName)
        {
            commands.Add(commandName);
            if (!string.IsNullOrEmpty(moduleName))
            {
                commands.Add(moduleName + "\\" + commandName);
            }
        }

        private static HashSet<string> ParseWindowsExtensions(string pathExtEnv)
        {
            var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".ps1"
            };

            if (!string.IsNullOrWhiteSpace(pathExtEnv))
            {
                foreach (var rawExt in pathExtEnv.Split(';'))
                {
                    var ext = rawExt.Trim();
                    if (!string.IsNullOrEmpty(ext))
                    {
                        if (ext[0] != '.')
                        {
                            ext = "." + ext;
                        }
                        extensions.Add(ext);
                    }
                }
            }
            else
            {
                extensions.Add(".com");
                extensions.Add(".exe");
                extensions.Add(".bat");
                extensions.Add(".cmd");
            }

            return extensions;
        }

        internal static bool IsFileSystemPathCommand(string commandName)
        {
            if (string.IsNullOrEmpty(commandName))
            {
                return false;
            }

            if (commandName[0] == '/' || commandName[0] == '\\')
            {
                return true;
            }

            if (commandName.Length >= 2)
            {
                char c0 = commandName[0];
                char c1 = commandName[1];

                // ./foo, .\foo, ~/foo, ~\foo
                if ((c0 == '.' || c0 == '~') && (c1 == '/' || c1 == '\\'))
                {
                    return true;
                }

                // Drive-qualified path like C:\tool or C:tool
                if (char.IsLetter(c0) && c1 == ':')
                {
                    return true;
                }

                // ../foo, ..\foo
                if (c0 == '.' && c1 == '.' && commandName.Length >= 3 && (commandName[2] == '/' || commandName[2] == '\\'))
                {
                    return true;
                }
            }

            return false;
        }

        internal static string GetUnquotedTokenText(Token token)
        {
            if (token == null)
            {
                return null;
            }

            if (token is StringToken stringToken)
            {
                return stringToken.Value;
            }

            return token.Extent.Text;
        }

        internal static bool IsPathCandidateText(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate) || candidate.Length > 1024)
            {
                return false;
            }

            // Skip flags/switches like -la or --flag
            if (candidate[0] == '-')
            {
                return false;
            }

            // Skip wildcards and characters invalid in filesystem paths
            if (candidate.IndexOfAny(s_invalidOrWildcardPathChars) >= 0)
            {
                return false;
            }

            // Never probe UNC network paths (\\server\share or //server/share) on the render thread
            // as unreachable SMB hosts can stall for tens of seconds.
            if (candidate.Length >= 2 &&
                ((candidate[0] == '\\' && candidate[1] == '\\') ||
                 (candidate[0] == '/' && candidate[1] == '/')))
            {
                return false;
            }

            // Reject URLs and non-filesystem PSDrive/colon tokens (only allow Windows drive letter at index 1).
            int colonIdx = candidate.IndexOf(':');
            if (colonIdx >= 0)
            {
                if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ||
                    colonIdx != 1 ||
                    !char.IsLetter(candidate[0]) ||
                    candidate.IndexOf(':', 2) >= 0)
                {
                    return false;
                }
            }

            return true;
        }

        internal bool IsExistingPath(Token token, EngineIntrinsics engineIntrinsics)
        {
            if (engineIntrinsics == null || token == null)
            {
                return false;
            }

            // Static expandable strings only (skip strings containing variables/subexpressions).
            if (token is StringExpandableToken expandable &&
                expandable.NestedTokens != null &&
                expandable.NestedTokens.Count > 0)
            {
                return false;
            }

            string candidate = GetUnquotedTokenText(token);
            if (!IsPathCandidateText(candidate))
            {
                return false;
            }

            string cwd = TryGetCurrentFileSystemDirectory(engineIntrinsics);
            return IsExistingPath(candidate, cwd, _clockTicks());
        }

        internal bool IsExistingPath(string candidate, string currentDirectory, long nowTicks)
        {
            if (!IsPathCandidateText(candidate))
            {
                return false;
            }

            string cacheKey = (currentDirectory ?? string.Empty) + "\0" + candidate;
            if (_existingPathCache.TryGetValue(cacheKey, out var cached) && nowTicks < cached.ExpiresAtTicks)
            {
                return cached.IsValid;
            }

            bool exists = ProbeExistingPath(candidate, currentDirectory);
            SetBoundedCacheEntry(_existingPathCache, MaxExistingPathCacheEntries, cacheKey, exists, nowTicks, PathCacheTtl);
            return exists;
        }

        private static bool ProbeExistingPath(string candidate, string currentDirectory)
        {
            try
            {
                string expanded = candidate;
                if (expanded == "~")
                {
                    expanded = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (string.IsNullOrEmpty(expanded))
                    {
                        return false;
                    }
                }
                else if (expanded.Length >= 2 && expanded[0] == '~' && (expanded[1] == '/' || expanded[1] == '\\'))
                {
                    string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (!string.IsNullOrEmpty(home))
                    {
                        expanded = Path.Combine(home, expanded.Substring(2));
                    }
                }

                string fullPath;
                if (Path.IsPathFullyQualified(expanded))
                {
                    fullPath = expanded;
                }
                else if (Path.IsPathRooted(expanded))
                {
                    // Root-relative path like \Windows on Windows: anchor to current drive root.
                    if (!string.IsNullOrEmpty(currentDirectory))
                    {
                        string root = Path.GetPathRoot(currentDirectory);
                        fullPath = !string.IsNullOrEmpty(root)
                            ? Path.Combine(root, expanded.TrimStart('\\', '/'))
                            : expanded;
                    }
                    else
                    {
                        fullPath = expanded;
                    }
                }
                else if (!string.IsNullOrEmpty(currentDirectory))
                {
                    fullPath = Path.Combine(currentDirectory, expanded);
                }
                else
                {
                    return false;
                }

                if (Path.Exists(fullPath))
                {
                    return true;
                }

                // Also recognize PowerShell wildcard-escaped paths such as '`[brackets`]' or 'back``tick.txt'
                if (candidate.IndexOf('`') >= 0)
                {
                    string unescaped = WildcardPattern.Unescape(fullPath);
                    if (!string.Equals(unescaped, fullPath, StringComparison.Ordinal) && Path.Exists(unescaped))
                    {
                        return true;
                    }
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        internal bool IsCommandValid(
            Token token,
            EngineIntrinsics engineIntrinsics,
            Ast ast,
            Func<string, Ast, bool> unresolvedCouldSucceed)
        {
            // When running without a PowerShell engine (e.g. unit tests), treat commands as valid.
            if (engineIntrinsics == null)
            {
                return true;
            }

            if (token == null)
            {
                return true;
            }

            // Dynamic command names (variables or expandable strings with nested variables/subexpressions)
            // cannot be statically declared invalid.
            if (token.Kind == TokenKind.Variable || token.Kind == TokenKind.SplattedVariable)
            {
                return true;
            }

            if (token is StringExpandableToken expandable &&
                expandable.NestedTokens != null &&
                expandable.NestedTokens.Count > 0)
            {
                return true;
            }

            string commandName = token is StringLiteralToken slt
                ? slt.Value
                : token.Extent.Text;

            if (string.IsNullOrWhiteSpace(commandName))
            {
                return true;
            }

            EnsurePathIndexUpToDate();
            EnsureModuleIndexUpToDate();

            long now = _clockTicks();

            // Relative and path-qualified commands are never stored in the global command cache.
            if (IsFileSystemPathCommand(commandName))
            {
                string cwd = TryGetCurrentFileSystemDirectory(engineIntrinsics);
                return IsValidFileSystemPath(commandName, cwd, now);
            }

            // Fast lock-free O(1) PATH and PSModulePath manifest index lookups (zero flicker).
            var pathCommands = _pathCommands;
            if (pathCommands != null && pathCommands.Contains(commandName))
            {
                return true;
            }

            var moduleCommands = _moduleCommands;
            if (moduleCommands != null && moduleCommands.Contains(commandName))
            {
                return true;
            }

            // Fast on-thread bounded TTL cache for PowerShell commands (aliases, functions, filters, cmdlets).
            if (_psCommandCache.TryGetValue(commandName, out var entry) && now < entry.ExpiresAtTicks)
            {
                if (entry.IsValid)
                {
                    return true;
                }

                return ast != null && unresolvedCouldSucceed != null && unresolvedCouldSucceed(commandName, ast);
            }

            if (ast != null && unresolvedCouldSucceed != null && unresolvedCouldSucceed(commandName, ast))
            {
                return true;
            }

            // Queue for debounced validation on the pipeline thread. Only arm/reset the debounce
            // timer when a newly-seen command is queued so typing arguments after a command does
            // not repeatedly push back its validation timer.
            bool addedPending = false;
            if (_pendingCommands.Count < MaxPendingCommands)
            {
                addedPending = _pendingCommands.Add(commandName);
            }

            if (addedPending)
            {
                _debounceTimer.Change(_debounceMs, Timeout.Infinite);
            }
            return false;
        }

        /// <summary>
        /// Must be called on the PowerShell pipeline thread (e.g. when _renderWaitHandle fires in ReadKey).
        /// Resolves any debounced commands safely on-thread and returns true if a re-render is needed.
        /// </summary>
        internal bool ProcessPending(EngineIntrinsics engineIntrinsics)
        {
            return ProcessPending(
                engineIntrinsics != null
                    ? (Func<string, bool>)(cmd => ResolveInMemoryPowerShellCommand(engineIntrinsics, cmd))
                    : null);
        }

        internal bool ProcessPending(Func<string, bool> resolver)
        {
            bool needsRender =
                Interlocked.Exchange(ref _pathIndexUpdated, 0) != 0 |
                Interlocked.Exchange(ref _moduleIndexUpdated, 0) != 0;

            if (_pendingCommands.Count == 0 || resolver == null)
            {
                return needsRender;
            }

            var pathCommands = _pathCommands;
            var moduleCommands = _moduleCommands;
            long now = _clockTicks();

            foreach (var cmd in _pendingCommands)
            {
                if ((pathCommands != null && pathCommands.Contains(cmd)) ||
                    (moduleCommands != null && moduleCommands.Contains(cmd)))
                {
                    needsRender = true;
                    continue;
                }

                bool valid = false;
                try
                {
                    valid = resolver(cmd);
                }
                catch
                {
                    valid = false;
                }

                SetCommandCacheEntry(cmd, valid, now);
                if (valid)
                {
                    needsRender = true;
                }
            }

            _pendingCommands.Clear();
            return needsRender;
        }

        internal bool IsValidFileSystemPath(string commandName, string currentDirectory, long nowTicks)
        {
            string cacheKey = (currentDirectory ?? string.Empty) + "\0" + commandName;
            if (_pathLookupCache.TryGetValue(cacheKey, out var cached) && nowTicks < cached.ExpiresAtTicks)
            {
                return cached.IsValid;
            }

            bool exists = ProbeFileSystemPath(commandName, currentDirectory);
            SetBoundedCacheEntry(_pathLookupCache, MaxPathCacheEntries, cacheKey, exists, nowTicks, PathCacheTtl);
            return exists;
        }

        private bool ProbeFileSystemPath(string commandName, string currentDirectory)
        {
            try
            {
                string expanded = commandName;
                if (expanded.Length >= 2 && expanded[0] == '~' && (expanded[1] == '/' || expanded[1] == '\\'))
                {
                    string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                    if (!string.IsNullOrEmpty(home))
                    {
                        expanded = Path.Combine(home, expanded.Substring(2));
                    }
                }

                string fullPath;
                if (Path.IsPathRooted(expanded))
                {
                    fullPath = expanded;
                }
                else if (!string.IsNullOrEmpty(currentDirectory))
                {
                    fullPath = Path.Combine(currentDirectory, expanded);
                }
                else
                {
                    return false;
                }

                if (File.Exists(fullPath))
                {
                    return true;
                }

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    var extensions = ParseWindowsExtensions(_getPathExtEnv());
                    string existingExt = Path.GetExtension(fullPath);
                    if (string.IsNullOrEmpty(existingExt) || !extensions.Contains(existingExt))
                    {
                        foreach (var ext in extensions)
                        {
                            if (File.Exists(fullPath + ext))
                            {
                                return true;
                            }
                        }
                    }
                }
            }
            catch
            {
                return false;
            }

            return false;
        }

        internal static string TryGetCurrentFileSystemDirectory(EngineIntrinsics engineIntrinsics)
        {
            try
            {
                return engineIntrinsics.SessionState?.Path?.CurrentFileSystemLocation?.ProviderPath;
            }
            catch
            {
                return null;
            }
        }

        private static bool ResolveInMemoryPowerShellCommand(EngineIntrinsics engineIntrinsics, string commandName)
        {
            // Handle module-qualified names like Microsoft.PowerShell.Utility\Write-Host
            // without triggering module auto-discovery.
            int slashIndex = commandName.IndexOf('\\');
            if (slashIndex > 0 && slashIndex < commandName.Length - 1)
            {
                string moduleName = commandName.Substring(0, slashIndex);
                string leafName = commandName.Substring(slashIndex + 1);
                foreach (var cmdInfo in engineIntrinsics.InvokeCommand.GetCommands(leafName, InMemoryCommandTypes, nameIsPattern: false))
                {
                    if (string.Equals(cmdInfo.ModuleName, moduleName, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }

                return false;
            }

            return engineIntrinsics.InvokeCommand
                .GetCommands(commandName, InMemoryCommandTypes, nameIsPattern: false)
                .Any();
        }

        internal void SetCommandCacheEntry(string commandName, bool isValid, long nowTicks)
        {
            TimeSpan ttl = isValid ? PositiveCacheTtl : NegativeCacheTtl;
            SetBoundedCacheEntry(_psCommandCache, MaxCommandCacheEntries, commandName, isValid, nowTicks, ttl);
        }

        internal bool TryGetCachedCommand(string commandName, long nowTicks, out bool isValid)
        {
            if (_psCommandCache.TryGetValue(commandName, out var entry) && nowTicks < entry.ExpiresAtTicks)
            {
                isValid = entry.IsValid;
                return true;
            }

            isValid = false;
            return false;
        }

        internal void SetPathCommandsForTest(HashSet<string> pathCommands, string pathKey)
        {
            _pathCommands = pathCommands;
            _pathCommandIndex = pathCommands != null ? CanonicalCommandIndex.Create(pathCommands) : null;
            _indexedPathKey = pathKey;
        }

        internal void SetModuleCommandsForTest(HashSet<string> moduleCommands, string modulePathKey)
        {
            _moduleCommands = moduleCommands;
            _moduleCommandIndex = moduleCommands != null ? CanonicalCommandIndex.Create(moduleCommands) : null;
            _indexedModulePathKey = modulePathKey;
        }

        internal void SetSessionCommandsForTest(IEnumerable<string> sessionCommands)
        {
            _sessionCommandIndex = sessionCommands != null ? CanonicalCommandIndex.Create(sessionCommands) : null;
            _sessionCommandIndexExpiresAtTicks = _clockTicks() + SessionCommandIndexTtl.Ticks;
        }

        internal void EnsureSessionCommandIndex(EngineIntrinsics engineIntrinsics)
        {
            if (engineIntrinsics == null)
            {
                return;
            }

            long now = _clockTicks();
            if (_sessionCommandIndex != null && now < _sessionCommandIndexExpiresAtTicks)
            {
                return;
            }

            try
            {
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var cmd in engineIntrinsics.InvokeCommand.GetCommands("*", InMemoryCommandTypes, nameIsPattern: true))
                {
                    if (!string.IsNullOrEmpty(cmd?.Name))
                    {
                        names.Add(cmd.Name);
                    }
                }

                _sessionCommandIndex = CanonicalCommandIndex.Create(names);
                _sessionCommandIndexExpiresAtTicks = now + SessionCommandIndexTtl.Ticks;
            }
            catch
            {
                // Never fail prompt/render if runspace command enumeration is unavailable.
            }
        }

        /// <summary>
        /// Resolves the canonical PowerShell casing for an exact command name (session cmdlets,
        /// functions, aliases, and PSModulePath manifest exports). Native PATH executables are
        /// excluded so Windows System32 ALL-CAPS filenames (e.g. ARP.EXE) are never promoted.
        /// </summary>
        internal bool TryGetCanonicalCommandName(
            string typedCommand,
            EngineIntrinsics engineIntrinsics,
            out string canonicalName)
        {
            canonicalName = null;
            if (string.IsNullOrEmpty(typedCommand) || IsFileSystemPathCommand(typedCommand))
            {
                return false;
            }

            EnsureSessionCommandIndex(engineIntrinsics);
            EnsurePathIndexUpToDate();
            EnsureModuleIndexUpToDate();

            string candidate = null;
            var sessionIdx = _sessionCommandIndex;
            if (sessionIdx != null && sessionIdx.TryGetExact(typedCommand, out string sessionName))
            {
                candidate = sessionName;
            }
            else
            {
                var moduleIdx = _moduleCommandIndex;
                if (moduleIdx != null && moduleIdx.TryGetExact(typedCommand, out string moduleName))
                {
                    candidate = moduleName;
                }
            }

            if (candidate == null ||
                candidate.Length != typedCommand.Length ||
                string.Equals(typedCommand, candidate, StringComparison.Ordinal))
            {
                return false;
            }

            // On Unix, if an exact-case PATH executable exists matching what the user typed,
            // never rewrite it to a differently-cased PowerShell command.
            var pathIdx = _pathCommandIndex;
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) &&
                pathIdx != null &&
                pathIdx.TryGetExact(typedCommand, out string pathName) &&
                string.Equals(pathName, typedCommand, StringComparison.Ordinal))
            {
                return false;
            }

            canonicalName = candidate;
            return true;
        }

        /// <summary>
        /// Computes the render-only visual casing for a command prefix using the case-sensitive
        /// longest common prefix (LCP) across all matching PowerShell session/module commands,
        /// while treating PATH executables as lowercase conflict blockers so prefixes like "g"
        /// (matching both "git" and "Get-*") or "arp" stay lowercase without flicker.
        /// </summary>
        internal string TryGetVisualCommandCasing(string typedPrefix, EngineIntrinsics engineIntrinsics)
        {
            if (string.IsNullOrEmpty(typedPrefix) || IsFileSystemPathCommand(typedPrefix))
            {
                return null;
            }

            EnsureSessionCommandIndex(engineIntrinsics);
            EnsurePathIndexUpToDate();
            EnsureModuleIndexUpToDate();

            int len = typedPrefix.Length;
            char[] agreed = new char[len];
            bool[] conflicted = new bool[len];
            bool anyMatch = false;
            bool hasExactCaseMatch = false;

            var sessionIdx = _sessionCommandIndex;
            sessionIdx?.AccumulatePrefixCasing(typedPrefix, agreed, conflicted, ref anyMatch, ref hasExactCaseMatch, forceLowercaseBlocker: false);

            var moduleIdx = _moduleCommandIndex;
            moduleIdx?.AccumulatePrefixCasing(typedPrefix, agreed, conflicted, ref anyMatch, ref hasExactCaseMatch, forceLowercaseBlocker: false);

            // Treat PATH binaries as lowercase blockers on Windows (to avoid System32 ALL-CAPS
            // names like ARP.EXE promoting case) and exact-case blockers on Unix.
            var pathIdx = _pathCommandIndex;
            bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            pathIdx?.AccumulatePrefixCasing(typedPrefix, agreed, conflicted, ref anyMatch, ref hasExactCaseMatch, forceLowercaseBlocker: isWindows);

            if (!anyMatch || hasExactCaseMatch)
            {
                return null;
            }

            bool changed = false;
            for (int i = 0; i < len; i++)
            {
                if (conflicted[i])
                {
                    agreed[i] = typedPrefix[i];
                }
                else if (agreed[i] != typedPrefix[i])
                {
                    changed = true;
                }
            }

            return changed ? new string(agreed) : null;
        }

        /// <summary>
        /// Finds a Fish-style fallback command suggestion strictly longer than
        /// <paramref name="typedPrefix"/> across session, PSModulePath, and PATH indexes.
        /// Prefers exact-case prefix matches over case-insensitive matches, and skips noisy
        /// module-qualified or Windows extension variants unless explicitly typed.
        /// </summary>
        internal string TryGetCommandSuggestion(string typedPrefix, EngineIntrinsics engineIntrinsics)
        {
            if (string.IsNullOrEmpty(typedPrefix) || IsFileSystemPathCommand(typedPrefix))
            {
                return null;
            }

            EnsureSessionCommandIndex(engineIntrinsics);
            EnsurePathIndexUpToDate();
            EnsureModuleIndexUpToDate();

            bool allowModuleQualified = typedPrefix.IndexOf('\\') >= 0;
            bool isWindows = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);
            bool skipWindowsPathExt = isWindows && typedPrefix.IndexOf('.') < 0;

            string bestExactCase = null;
            string bestAnyCase = null;

            _sessionCommandIndex?.AccumulatePrefixSuggestion(
                typedPrefix, allowModuleQualified, skipPathExtensions: false, normalizeAllCaps: false,
                ref bestExactCase, ref bestAnyCase);

            _moduleCommandIndex?.AccumulatePrefixSuggestion(
                typedPrefix, allowModuleQualified, skipPathExtensions: false, normalizeAllCaps: false,
                ref bestExactCase, ref bestAnyCase);

            _pathCommandIndex?.AccumulatePrefixSuggestion(
                typedPrefix, allowModuleQualified: true, skipPathExtensions: skipWindowsPathExt, normalizeAllCaps: isWindows,
                ref bestExactCase, ref bestAnyCase);

            return bestExactCase ?? bestAnyCase;
        }

        private static void SetBoundedCacheEntry(
            Dictionary<string, CacheEntry> cache,
            int maxEntries,
            string key,
            bool isValid,
            long nowTicks,
            TimeSpan ttl)
        {
            if (!cache.ContainsKey(key) && cache.Count >= maxEntries)
            {
                EvictEntries(cache, maxEntries, nowTicks);
            }

            cache[key] = new CacheEntry
            {
                IsValid = isValid,
                ExpiresAtTicks = nowTicks + ttl.Ticks
            };
        }

        private static void EvictEntries(Dictionary<string, CacheEntry> cache, int maxEntries, long nowTicks)
        {
            // First pass: remove expired entries.
            var toRemove = new List<string>();
            foreach (var kvp in cache)
            {
                if (nowTicks >= kvp.Value.ExpiresAtTicks)
                {
                    toRemove.Add(kvp.Key);
                }
            }

            for (int i = 0; i < toRemove.Count; i++)
            {
                cache.Remove(toRemove[i]);
            }

            if (cache.Count < maxEntries)
            {
                return;
            }

            // Second pass: evict earliest-expiring quarter of entries to stay bounded.
            int evictCount = Math.Max(1, maxEntries / 4);
            var oldest = cache
                .OrderBy(kvp => kvp.Value.ExpiresAtTicks)
                .Take(evictCount)
                .Select(kvp => kvp.Key)
                .ToList();

            for (int i = 0; i < oldest.Count; i++)
            {
                cache.Remove(oldest[i]);
            }
        }
    }

    /// <summary>
    /// Immutable case-insensitive lookup table preserving canonical command casing with
    /// O(1) exact lookup and O(log N) sorted prefix range scanning.
    /// </summary>
    internal sealed class CanonicalCommandIndex
    {
        private readonly Dictionary<string, string> _exactMap;
        private readonly string[] _sortedNames;

        private CanonicalCommandIndex(Dictionary<string, string> exactMap, string[] sortedNames)
        {
            _exactMap = exactMap;
            _sortedNames = sortedNames;
        }

        internal static CanonicalCommandIndex Create(IEnumerable<string> names)
        {
            var exactMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (names != null)
            {
                foreach (var name in names)
                {
                    if (!string.IsNullOrEmpty(name) && !exactMap.ContainsKey(name))
                    {
                        exactMap[name] = name;
                    }
                }
            }

            var sorted = new string[exactMap.Count];
            exactMap.Keys.CopyTo(sorted, 0);
            Array.Sort(sorted, StringComparer.OrdinalIgnoreCase);
            return new CanonicalCommandIndex(exactMap, sorted);
        }

        internal bool TryGetExact(string name, out string canonical)
        {
            return _exactMap.TryGetValue(name, out canonical);
        }

        internal void AccumulatePrefixCasing(
            string typedPrefix,
            char[] agreed,
            bool[] conflicted,
            ref bool anyMatch,
            ref bool hasExactCaseMatch,
            bool forceLowercaseBlocker)
        {
            if (hasExactCaseMatch || _sortedNames.Length == 0 || string.IsNullOrEmpty(typedPrefix))
            {
                return;
            }

            int len = typedPrefix.Length;
            int idx = LowerBound(_sortedNames, typedPrefix);
            while (idx < _sortedNames.Length)
            {
                string candidate = _sortedNames[idx++];
                if (!candidate.StartsWith(typedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                // Exact-length exact-case match means the user already typed a valid exact command.
                if (candidate.Length == len)
                {
                    bool exactMatch = true;
                    for (int i = 0; i < len; i++)
                    {
                        char c = forceLowercaseBlocker ? char.ToLowerInvariant(candidate[i]) : candidate[i];
                        if (c != typedPrefix[i])
                        {
                            exactMatch = false;
                            break;
                        }
                    }

                    if (exactMatch)
                    {
                        hasExactCaseMatch = true;
                        return;
                    }
                }

                bool allConflicted = true;
                for (int i = 0; i < len; i++)
                {
                    char c = forceLowercaseBlocker ? char.ToLowerInvariant(candidate[i]) : candidate[i];
                    if (!anyMatch)
                    {
                        agreed[i] = c;
                        allConflicted = false;
                    }
                    else if (!conflicted[i])
                    {
                        if (agreed[i] != c)
                        {
                            conflicted[i] = true;
                        }
                        else
                        {
                            allConflicted = false;
                        }
                    }
                }

                anyMatch = true;
                if (allConflicted)
                {
                    return;
                }
            }
        }

        internal void AccumulatePrefixSuggestion(
            string typedPrefix,
            bool allowModuleQualified,
            bool skipPathExtensions,
            bool normalizeAllCaps,
            ref string bestExactCase,
            ref string bestAnyCase)
        {
            if (_sortedNames.Length == 0 || string.IsNullOrEmpty(typedPrefix))
            {
                return;
            }

            int len = typedPrefix.Length;
            int idx = LowerBound(_sortedNames, typedPrefix);
            while (idx < _sortedNames.Length)
            {
                string raw = _sortedNames[idx++];
                if (!raw.StartsWith(typedPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                if (raw.Length <= len)
                {
                    continue;
                }

                if (!allowModuleQualified && raw.IndexOf('\\') >= 0)
                {
                    continue;
                }

                if (skipPathExtensions && HasCommonWindowsExecutableExtension(raw))
                {
                    continue;
                }

                string candidate = normalizeAllCaps && IsAllAsciiUppercase(raw)
                    ? raw.ToLowerInvariant()
                    : raw;

                if (candidate.StartsWith(typedPrefix, StringComparison.Ordinal))
                {
                    if (bestExactCase == null || StringComparer.OrdinalIgnoreCase.Compare(candidate, bestExactCase) < 0)
                    {
                        bestExactCase = candidate;
                    }
                    // Since _sortedNames is sorted OrdinalIgnoreCase, no later candidate in this
                    // index can beat the first exact-case match we found here.
                    break;
                }

                if (bestAnyCase == null || StringComparer.OrdinalIgnoreCase.Compare(candidate, bestAnyCase) < 0)
                {
                    bestAnyCase = candidate;
                }
            }
        }

        private static bool HasCommonWindowsExecutableExtension(string name)
        {
            return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".com", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsAllAsciiUppercase(string s)
        {
            bool hasLetter = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= 'a' && c <= 'z')
                {
                    return false;
                }
                if (c >= 'A' && c <= 'Z')
                {
                    hasLetter = true;
                }
            }

            return hasLetter;
        }

        internal static int LowerBound(string[] sorted, string value)
        {
            int lo = 0;
            int hi = sorted.Length;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (StringComparer.OrdinalIgnoreCase.Compare(sorted[mid], value) < 0)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo;
        }
    }
}
