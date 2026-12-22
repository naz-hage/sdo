using GitHubRelease;
using Launcher.Services;
using Nbuild.Services;
using NbuildTasks;
using Ntools;
using Sdo.Git;
using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Nbuild
{
    public static class Command
    {
        private const string SupportedVersion = "1.2.0";
        private const int MsiReturnCodeRestartRequired = 1603;
        public static readonly string DefaultAppsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "sdo", "apps.yaml");
        private static string DownloadsDirectory = $"{Environment.GetEnvironmentVariable("Temp")}\\nb"; // "C:\\sdo-downloads" $"{Environment.GetEnvironmentVariable("Temp")}\\nb"
        private static bool Verbose = false;
        private static bool ValidJson = false;
        private static readonly HttpClient LatestVersionClient = CreateLatestVersionClient();

        public static bool TestMode
        {
            get { return _testMode; }
            set
            {
                _testMode = IsTestMode() ? value : throw new InvalidOperationException("TestMode can only be set in test mode.");
            }
        }

        private static bool _testMode = IsTestMode();
        // Factory for creating IReleaseService instances. Can be overridden in tests.
        public static ReleaseServiceFactory? ReleaseServiceFactory { get; set; } = repo => new ReleaseServiceAdapter(repo);
        internal static Func<string, string, Task<ResultDownload>> DownloadFileAsync { get; set; } = Nfile.DownloadAsync;

        static Command()
        {
            // Examine this method when we implement the logic to require admin
            DownloadsDirectory = !TestMode || Ntools.CurrentProcess.IsElevated() ? "C:\\sdo-downloads" : $"{Environment.GetEnvironmentVariable("Temp")}\\nb";

            if (!Directory.Exists(DownloadsDirectory)) Directory.CreateDirectory(DownloadsDirectory);

        }

        private static bool IsTestMode()
        {
            // Check if running in GitHub Actions
            var githubActions = Environment.GetEnvironmentVariable("LOCAL_TEST", EnvironmentVariableTarget.User);
            if (!string.IsNullOrEmpty(githubActions) && githubActions.Equals("true", StringComparison.CurrentCultureIgnoreCase))
            {
                return true; // Running in GitHub Actions, in test mode
            }

            // default is not in test mode
            return false;
        }

        private static bool CanRunCommand(bool modifyAcls = true)
        {
            var testMode = IsTestMode();

            if (!Ntools.CurrentProcess.IsElevated())
            {
                if (!testMode)
                {
                    return false;
                }
            }
            else
            {
                if (!UpdateDownloadsDirectoryAcls(modifyAcls)) return false;
            }

            if (!Directory.Exists(DownloadsDirectory)) Directory.CreateDirectory(DownloadsDirectory);

            // all good caller allowed to run this command
            return true;
        }

        private static bool UpdateDownloadsDirectoryAcls(bool modifyAcls)
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) && modifyAcls)
            {
                var folder = $"{Environment.GetFolderPath(Environment.SpecialFolder.System)}";
                var process = new Process
                {
                    StartInfo =
                        {
                            WorkingDirectory = Environment.CurrentDirectory,
                            FileName = $"{folder}\\icacls.exe",
                            Arguments = $"{DownloadsDirectory} /grant Administrators:(OI)(CI)F /inheritance:r",
                            RedirectStandardOutput = true,
                            RedirectStandardError = true,
                            WindowStyle = ProcessWindowStyle.Hidden,
                            CreateNoWindow = true,
                            UseShellExecute = false
                        }
                };
                // update ACL on DownloadsDirectory
                var resultInstall = process.LockStart(Verbose);
                if (resultInstall.IsSuccess())
                {
                    ConsoleHelper.WriteSuccess($"{DownloadsDirectory} ACL updated.");
                    return true;
                }
                else
                {

                    ConsoleHelper.WriteError($"{DownloadsDirectory} ACL failed to update: {resultInstall.Output[0]}");
                    return false;
                }
            }
            else
            {
                return true;
            }
        }

        public static ResultHelper Install(string? json, string? name, string? version, bool verbose = false, bool dryRun = false)
        {
            Verbose = verbose;
            ResultHelper result = ResultHelper.New();

            if (dryRun)
            {
                string msg;
                if (!string.IsNullOrEmpty(name))
                {
                    // Even in dry-run, search to check if app exists and list available if not found
                    try
                    {
                        var manifestPath = ResolveAndDisplayManifest(json);
                        var foundApps = GetAppsFromCurrentDirectory(name, version, out var availableApps, manifestPath);
                        if (!foundApps.Any())
                        {
                            // No matching app found - show message but still succeed (it's dry-run)
                            ConsoleHelper.WriteError($"No apps found matching '{name}'");
                            if (availableApps.Any())
                            {
                                ConsoleHelper.WriteLine("Available applications found in:");
                                ConsoleHelper.WriteLine($"  - {Directory.GetCurrentDirectory()}");
                                ConsoleHelper.WriteLine($"  - {Path.GetDirectoryName(DefaultAppsFile)}");
                                ConsoleHelper.WriteLine("Applications:");
                                foreach (var app in availableApps.OrderBy(a => a))
                                {
                                    ConsoleHelper.WriteLine($"  - {app}");
                                }
                            }
                            msg = $"DRY-RUN: No apps found matching '{name}'";
                            return ResultHelper.Success(msg);
                        }

                        // Found apps - show details in dry-run
                        msg = $"DRY-RUN: would install app '{name}' from current directory (JSON discovery)";
                        ConsoleHelper.WriteWarning(msg);
                        
                        // Show version details of found apps
                        foreach (var app in foundApps)
                        {
                            ConsoleHelper.WriteWarning($"  - {app.Name} - Version: {app.Version}");
                        }
                        return ResultHelper.Success(msg);
                    }
                    catch (Exception ex)
                    {
                        msg = $"DRY-RUN: Error searching for apps: {ex.Message}";
                        return ResultHelper.Success(msg);
                    }
                }
                else if (!string.IsNullOrEmpty(json))
                {
                    msg = $"DRY-RUN: would install apps from json: {json}";
                }
                else
                {
                    msg = "DRY-RUN: would install apps from json: <default>";
                }
                ConsoleHelper.WriteWarning(msg);
                return ResultHelper.Success(msg);
            }

            if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(json))
            {
                return ResultHelper.Fail(-1, "Either json file path or app name must be provided");
            }

            IEnumerable<NbuildApp> apps;

            if (!string.IsNullOrEmpty(name))
            {
                var manifestPath = ResolveAndDisplayManifest(json);
                apps = GetAppsFromCurrentDirectory(name, version, out var availableApps, manifestPath);
                // Materialize the enumerable to avoid multiple enumeration
                var appsList = apps.ToList();

                if (!appsList.Any())
                {
                    string errorMsg = $"No apps found matching '{name}'";
                    if (availableApps.Any())
                    {
                        errorMsg += "\nAvailable applications found in:";
                        errorMsg += $"\n  - {Directory.GetCurrentDirectory()}";
                        errorMsg += $"\n  - {Path.GetDirectoryName(DefaultAppsFile)}";
                        errorMsg += "\nApplications:";
                        foreach (var app in availableApps.OrderBy(a => a))
                        {
                            errorMsg += $"\n  - {app}";
                        }
                    }
                    return ResultHelper.Fail(-1, errorMsg);
                }

                if (!CanRunCommand()) return ResultHelper.Fail(-1, $"You must run this command as an administrator");

                foreach (var app in appsList)
                {
                    result = Install(app, verbose);
                    if (!result.IsSuccess())
                    {
                        break;
                    }

                    // Print the stored hash of the app file name
                    if (!string.IsNullOrEmpty(app.StoredHash))
                    {
                        ConsoleHelper.WriteWarning($"Stored hash for {app.AppFileName}: {app.StoredHash.ToLowerInvariant()}");
                    }
                }

                return result;
            }
            else if (!string.IsNullOrEmpty(json))
            {
                // JSON-only installs retain the existing behavior of installing every app in the file.
                var manifestPath = ResolveAndDisplayManifest(json);
                apps = GetApps(manifestPath);
            }
            else
            {
                return ResultHelper.Fail(-1, "Either json file path or app name must be provided");
            }

            // This code path is for JSON-based installs only
            var jsonAppsList = apps.ToList();

            if (!jsonAppsList.Any()) return ResultHelper.Fail(-1, $"No apps found to install");
            if (!CanRunCommand()) return ResultHelper.Fail(-1, $"You must run this command as an administrator");

            if (Verbose) ConsoleHelper.WriteWarning($"{jsonAppsList.Count} apps to install.");

            foreach (var app in jsonAppsList)
            {
                result = Install(app, verbose);
                if (!result.IsSuccess())
                {
                    break;
                }

                // Print the stored hash of the app file name
                if (!string.IsNullOrEmpty(app.StoredHash))
                {
                    ConsoleHelper.WriteWarning($"Stored hash for {app.AppFileName}: {app.StoredHash.ToLowerInvariant()}");
                }
            }

            return result;
        }

        /// <summary>
        /// Updates a named application when the manifest version is newer than the installed version.
        /// </summary>
        public static ResultHelper InstallLatest(
            string? yaml,
            string? name,
            string? version,
            bool verbose = false,
            bool dryRun = false,
            bool latest = false)
        {
            Verbose = verbose;

            if (string.IsNullOrWhiteSpace(name))
            {
                return ResultHelper.Fail(-1, "The application name is required.");
            }

            List<NbuildApp> apps;
            List<string> availableApps;
            try
            {
                var manifestPath = ResolveAndDisplayManifest(yaml);
                apps = GetAppsFromCurrentDirectory(name, version, out availableApps, manifestPath);
            }
            catch (Exception ex)
            {
                return ResultHelper.Fail(-1, $"Failed to load apps.yaml: {ex.Message}");
            }

            if (!apps.Any())
            {
                ConsoleHelper.WriteError($"No apps found matching '{name}'");
                if (availableApps.Any())
                {
                    ConsoleHelper.WriteLine("Available applications:");
                    foreach (var availableApp in availableApps.OrderBy(app => app))
                    {
                        ConsoleHelper.WriteLine($"  - {availableApp}");
                    }
                }

                return ResultHelper.Fail(-1, $"No apps found matching '{name}'");
            }

            if (dryRun)
            {
                foreach (var app in apps)
                {
                    var installedVersion = GetAppFileVersion(app);
                    var isInstalled = IsAppInstalled(app);
                    var installedDisplayVersion = installedVersion ??
                        (isInstalled ? "installed (version unknown)" : null);
                    var targetVersion = app.Version;
                    var targetUrl = app.WebDownloadFile;
                    if (latest)
                    {
                        if (!TryGetLatestVersion(app, out targetVersion, out targetUrl, out var error))
                        {
                            return ResultHelper.Fail(-1, error);
                        }
                    }

                    if (Verbose)
                    {
                        ConsoleHelper.WriteVerbose($"Latest version URL: {targetUrl}");
                    }

                    if (!IsUpdateRequired(app, installedVersion, targetVersion, checkHash: !latest))
                    {
                        ConsoleHelper.WriteWarning($"DRY-RUN: {app.Name} {installedVersion ?? targetVersion} is already up-to-date.");
                    }
                    else
                    {
                        ConsoleHelper.WriteWarning($"DRY-RUN: would update app '{app.Name}' from {installedDisplayVersion ?? "not installed"} to {targetVersion}");
                    }
                }

                return ResultHelper.Success();
            }

            if (!CanRunCommand())
            {
                return ResultHelper.Fail(-1, "You must run this command as an administrator");
            }

            var finalResult = ResultHelper.Success();
            foreach (var app in apps)
            {
                var installedVersion = GetAppFileVersion(app);
                var isInstalled = IsAppInstalled(app);
                var targetVersion = app.Version;
                var targetUrl = app.WebDownloadFile;
                if (latest)
                {
                    if (!TryGetLatestVersion(app, out targetVersion, out targetUrl, out var error))
                    {
                        return ResultHelper.Fail(-1, error);
                    }
                }

                if (!IsUpdateRequired(app, installedVersion, targetVersion, checkHash: !latest))
                {
                    if (Verbose)
                    {
                        ConsoleHelper.WriteVerbose($"Latest version URL: {targetUrl}");
                    }

                    ConsoleHelper.WriteWarning($"{app.Name} {installedVersion ?? targetVersion} is already up-to-date.");
                    continue;
                }

                if (Verbose)
                {
                    ConsoleHelper.WriteVerbose($"Latest version URL: {targetUrl}");
                }

                if ((!string.IsNullOrEmpty(installedVersion) || isInstalled) &&
                    app.UpdateInPlace != true)
                {
                    var uninstallResult = Uninstall(app, force: true);
                    if (!uninstallResult.IsSuccess())
                    {
                        return ResultHelper.Fail(uninstallResult.Code, $"Failed to remove {app.Name} before update: {uninstallResult.GetFirstOutput()}");
                    }
                }

                if (latest)
                {
                    ApplyAppVersion(app, targetVersion);
                    if (!string.IsNullOrEmpty(targetUrl))
                    {
                        app.WebDownloadFile = targetUrl;
                    }
                }

                finalResult = Install(app, verbose);
                if (!finalResult.IsSuccess())
                {
                    return finalResult;
                }
            }

            return finalResult;
        }

        public static ResultHelper Uninstall(
            string? json,
            bool verbose = false,
            bool dryRun = false,
            string? name = null,
            string? version = null)
        {
            Verbose = verbose;
            ResultHelper result = ResultHelper.New();
            string manifestPath;
            try
            {
                manifestPath = ResolveAndDisplayManifest(json);
            }
            catch (Exception exception)
            {
                return ResultHelper.Fail(-1, exception.Message);
            }

            if (dryRun)
            {
                var target = string.IsNullOrEmpty(name) ? "apps" : $"app '{name}'";
                var msg = $"DRY-RUN: would uninstall {target} from {Path.GetFullPath(manifestPath)}";
                ConsoleHelper.WriteWarning(msg);
                return ResultHelper.Success(msg);
            }
            if (!CanRunCommand()) return ResultHelper.Fail(-1, $"You must run this command as an administrator");

            var apps = string.IsNullOrEmpty(name)
                ? GetApps(manifestPath)
                : GetAppsFromCurrentDirectory(name, version, out _, manifestPath);
            if (apps == null) return ResultHelper.Fail(-1, $"Invalid json input");

            var appList = apps.ToList();
            if (!appList.Any())
            {
                return ResultHelper.Fail(-1, $"No apps found matching '{name}'");
            }

            if (Verbose) ConsoleHelper.WriteWarning($"{appList.Count} apps to Uninstall.");

            foreach (var app in appList)
            {
                result = Uninstall(app);
                if (!result.IsSuccess())
                {
                    // display error message and continue to next app
                    ConsoleHelper.WriteError($"{result.GetFirstOutput()}");
                }
            }

            return result;
        }

        public static ResultHelper List(
            string? json,
            bool verbose = false,
            string? name = null,
            string? version = null,
            bool latest = true)
        {
            Verbose = verbose;

            var manifestPath = ResolveAndDisplayManifest(json);
            var apps = GetApps(manifestPath)
                .Where(app =>
                    (string.IsNullOrWhiteSpace(name) ||
                     string.Equals(app.Name, name, StringComparison.OrdinalIgnoreCase)) &&
                    (string.IsNullOrWhiteSpace(version) ||
                     string.Equals(app.Version, version, StringComparison.OrdinalIgnoreCase)))
                .ToList();

            if (!apps.Any())
            {
                var filter = string.IsNullOrWhiteSpace(name)
                    ? string.Empty
                    : $" matching '{name}'";
                return ResultHelper.Fail(-1, $"No apps found to list{filter}");
            }

            var rows = new List<(string Name, string Installed, string Manifest, string Latest, string Link, ConsoleColor InstalledColor)>();
            foreach (var app in apps)
            {
                var installedVersion = GetAppFileVersion(app);
                var isInstalled = IsAppInstalled(app);
                var installed = installedVersion ??
                    (isInstalled ? "installed" : "not installed");
                var installedColor = !isInstalled
                    ? ConsoleColor.Cyan
                    : IsManifestVersionMatch(installedVersion, app.Version)
                        ? ConsoleColor.Green
                        : ConsoleColor.Yellow;
                var latestVersion = latest ? "Unresolved" : "not requested";
                var link = GetLatestReleaseLink(app);

                if (latest && TryGetLatestVersion(app, out var discoveredVersion, out _, out _))
                {
                    latestVersion = discoveredVersion ?? "Unresolved";
                }

                rows.Add((
                    app.Name ?? string.Empty,
                    installed,
                    app.Version ?? string.Empty,
                    latestVersion,
                    link,
                    installedColor));
            }

            var nameWidth = Math.Max("Name".Length, rows.Max(row => row.Name.Length));
            var installedWidth = Math.Max("Installed".Length, rows.Max(row => row.Installed.Length));
            var manifestWidth = Math.Max("Manifest".Length, rows.Max(row => row.Manifest.Length));
            var latestWidth = Math.Max("Latest".Length, rows.Max(row => row.Latest.Length));
            var linkWidth = Math.Max("Link".Length, rows.Max(row => row.Link.Length));

            ConsoleHelper.WriteWarning($"{rows.Count} apps to list:");
            ConsoleHelper.WriteWarning($"| {"Name".PadRight(nameWidth)} | {"Installed".PadRight(installedWidth)} | {"Manifest".PadRight(manifestWidth)} | {"Latest".PadRight(latestWidth)} | {"Link".PadRight(linkWidth)} |");
            foreach (var row in rows)
            {
                ConsoleHelper.WriteLine(
                    $"| {row.Name.PadRight(nameWidth)} | {row.Installed.PadRight(installedWidth)} | {row.Manifest.PadRight(manifestWidth)} | {row.Latest.PadRight(latestWidth)} | {row.Link.PadRight(linkWidth)} |",
                    row.InstalledColor);
            }

            Console.WriteLine();
            return ResultHelper.Success();
        }

        private static bool IsManifestVersionMatch(string? installedVersion, string? manifestVersion)
        {
            return !string.IsNullOrWhiteSpace(installedVersion) &&
                !string.IsNullOrWhiteSpace(manifestVersion) &&
                Version.TryParse(installedVersion, out var installed) &&
                Version.TryParse(manifestVersion, out var manifest) &&
                installed == manifest;
        }

        public static ResultHelper UpdateManifest(
            string? manifestPath,
            string? name = null,
            bool verbose = false,
            bool dryRun = false)
        {
            Verbose = verbose;

            string resolvedPath;
            try
            {
                resolvedPath = ResolveAndDisplayManifest(manifestPath);
            }
            catch (Exception exception)
            {
                return ResultHelper.Fail(-1, exception.Message);
            }

            if (!resolvedPath.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) &&
                !resolvedPath.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            {
                return ResultHelper.Fail(-1, "Manifest maintenance requires a YAML apps.yaml file.");
            }

            string content;
            try
            {
                content = File.ReadAllText(resolvedPath);
            }
            catch (Exception exception)
            {
                return ResultHelper.Fail(-1, $"Failed to read manifest '{resolvedPath}': {exception.Message}");
            }

            List<NbuildApp> apps;
            try
            {
                apps = GetApps(resolvedPath)
                    .Where(app => string.IsNullOrWhiteSpace(name) ||
                        string.Equals(app.Name, name, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            catch (Exception exception)
            {
                return ResultHelper.Fail(-1, $"Failed to load manifest '{resolvedPath}': {exception.Message}");
            }

            if (!apps.Any())
            {
                return ResultHelper.Fail(-1, string.IsNullOrWhiteSpace(name)
                    ? "No applications found in the manifest."
                    : $"No application named '{name}' was found in the manifest.");
            }

            var updates = new List<(NbuildApp App, string LatestVersion)>();
            var preview = new List<(NbuildApp App, string? LatestVersion, string? Error)>();
            foreach (var app in apps)
            {
                if (!TryGetLatestVersion(app, out var latestVersion, out _, out var error))
                {
                    preview.Add((app, null, error));
                    continue;
                }

                preview.Add((app, latestVersion, null));
                if (!string.IsNullOrWhiteSpace(latestVersion) &&
                    !string.Equals(app.Version, latestVersion, StringComparison.OrdinalIgnoreCase))
                {
                    updates.Add((app, latestVersion));
                }
            }

            foreach (var (app, latestVersion, error) in preview)
            {
                WriteManifestPreviewLine(app, latestVersion);
                if (verbose && !string.IsNullOrWhiteSpace(error))
                {
                    ConsoleHelper.WriteVerbose($"Latest version discovery failed for '{app.Name}': {error}");
                }
            }

            if (!updates.Any())
            {
                ConsoleHelper.WriteWarning("Manifest is already up to date.");
                return ResultHelper.Success();
            }

            if (dryRun)
            {
                return ResultHelper.Success("DRY-RUN: manifest was not modified.");
            }

            var updatedContent = content;
            var clearedHashes = new List<(string Name, string Version)>();
            foreach (var (app, latestVersion) in updates)
            {
                if (string.IsNullOrWhiteSpace(app.Name) || string.IsNullOrWhiteSpace(app.Version))
                {
                    return ResultHelper.Fail(-1, "Manifest contains an application without a name or version.");
                }

                var escapedName = Regex.Escape(app.Name);
                var blockPattern =
                    $@"(?ms)^(?<block>\s*-\s+Name:\s*[""']?{escapedName}[""']?.*?)(?=^\s*-\s+Name:|\z)";
                var blockMatch = Regex.Match(updatedContent, blockPattern);
                if (!blockMatch.Success)
                {
                    return ResultHelper.Fail(-1, $"Could not locate application '{app.Name}' in '{resolvedPath}'.");
                }

                var block = blockMatch.Groups["block"].Value;
                var replacementBlock = block.Replace(
                    app.Version,
                    latestVersion,
                    StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(app.StoredHash))
                {
                    replacementBlock = Regex.Replace(
                        replacementBlock,
                        @"(?m)^[ \t]*StoredHash:[^\r\n]*(?:\r?\n|$)",
                        string.Empty);
                    clearedHashes.Add((app.Name, latestVersion));
                }
                updatedContent = updatedContent.Remove(blockMatch.Groups["block"].Index, block.Length)
                    .Insert(blockMatch.Groups["block"].Index, replacementBlock);
            }

            try
            {
                File.WriteAllText(resolvedPath, updatedContent);
            }
            catch (Exception exception)
            {
                return ResultHelper.Fail(-1, $"Failed to write manifest '{resolvedPath}': {exception.Message}");
            }

            foreach (var (appName, version) in clearedHashes)
            {
                ConsoleHelper.WriteWarning(
                    $"Removed the outdated stored hash for '{appName}'; provide a hash for version {version}.");
            }
            ConsoleHelper.WriteSuccess($"Updated manifest: {resolvedPath}");
            return ResultHelper.Success();
        }

        private static void WriteManifestPreviewLine(
            NbuildApp app,
            string? latestVersion)
        {
            var currentVersion = app.Version ?? string.Empty;
            var appName = app.Name ?? string.Empty;
            if (string.IsNullOrWhiteSpace(latestVersion))
            {
                ConsoleHelper.WriteLine(
                    $"{appName}: {currentVersion} -> unable to identify latest version",
                    ConsoleColor.Red);
            }
            else if (string.Equals(currentVersion, latestVersion, StringComparison.OrdinalIgnoreCase))
            {
                ConsoleHelper.WriteLine(
                    $"{appName}: {currentVersion} -> {latestVersion}",
                    ConsoleColor.Green);
            }
            else
            {
                ConsoleHelper.WriteLine(
                    $"{appName}: {currentVersion} -> {latestVersion}",
                    GetManifestVersionChangeColor(currentVersion, latestVersion));
            }
        }

        private static ConsoleColor GetManifestVersionChangeColor(
            string currentVersion,
            string latestVersion)
        {
            if (!Version.TryParse(currentVersion, out var current) ||
                !Version.TryParse(latestVersion, out var latest))
            {
                return ConsoleColor.Magenta;
            }

            if (current.Major != latest.Major)
            {
                return ConsoleColor.Magenta;
            }

            if (current.Minor != latest.Minor)
            {
                return ConsoleColor.Yellow;
            }

            return ConsoleColor.Blue;
        }

        /// <summary>
        /// Resolves the manifest path, either from the provided argument or by searching for default locations, and displays the resolved path. Throws a FileNotFoundException if no manifest is found.
        /// </summary>
        /// <param name="manifestPath">The path to the manifest file, if provided.</param>
        /// <returns>The resolved manifest path.</returns>
        /// <exception cref="FileNotFoundException">Thrown if no manifest file is found.</exception>
        public static string ResolveManifestPath(string? manifestPath)
        {
            var resolvedPath = !string.IsNullOrWhiteSpace(manifestPath)
                ? manifestPath
                : new[]
                {
                    Path.Combine(Directory.GetCurrentDirectory(), "apps.yaml"),
                    Path.Combine(Directory.GetCurrentDirectory(), "dev-setup", "apps.yaml"),
                    Path.Combine(AppContext.BaseDirectory, "apps.yaml"),
                    DefaultAppsFile
                }.FirstOrDefault(File.Exists)
                ?? throw new FileNotFoundException("No apps.yaml manifest was found.");

            return resolvedPath;
        }

        private static string ResolveAndDisplayManifest(string? manifestPath)
        {
            var resolvedPath = ResolveManifestPath(manifestPath);
            ConsoleHelper.WriteInfo($"Using tool manifest: {Path.GetFullPath(resolvedPath)}");
            return resolvedPath;
        }

        private static string GetLatestReleaseLink(NbuildApp app)
        {
            var discoveryUrl = app.LatestVersionUrl ?? app.WebDownloadFile;
            if (TryParseGitHubRepository(discoveryUrl, out var repository))
            {
                return $"https://github.com/{repository}/releases/latest";
            }

            return discoveryUrl ?? string.Empty;
        }

        public static ResultHelper Download(
            string? json,
            bool verbose = false,
            bool dryRun = false,
            string? name = null,
            string? version = null)
        {
            Verbose = verbose;

            string manifestPath;
            try
            {
                manifestPath = ResolveAndDisplayManifest(json);
            }
            catch (Exception exception)
            {
                return ResultHelper.Fail(-1, exception.Message);
            }

            // Preserve dry-run behavior for an explicitly supplied manifest:
            // callers can preview the command without requiring that file to exist.
            if (dryRun && !string.IsNullOrWhiteSpace(json))
            {
                var msg = $"DRY-RUN: would download from {Path.GetFullPath(manifestPath)}";
                ConsoleHelper.WriteWarning(msg);
                return ResultHelper.Success(msg);
            }

            IEnumerable<NbuildApp> apps;
            if (!string.IsNullOrWhiteSpace(name))
            {
                apps = GetAppsFromCurrentDirectory(name, version, out _, manifestPath);
            }
            else
            {
                apps = GetApps(manifestPath);
            }

            var appList = apps?.ToList() ?? [];
            if (!appList.Any())
            {
                var message = string.IsNullOrWhiteSpace(name)
                    ? "No applications found in the manifest."
                    : $"No apps found matching '{name}'";
                return ResultHelper.Fail(-1, message);
            }

            // Respect dry-run: do not perform downloads or print the downloads table.
            if (dryRun)
            {
                var msg = $"DRY-RUN: would download from {Path.GetFullPath(manifestPath)}";
                ConsoleHelper.WriteWarning(msg);
                return ResultHelper.Success(msg);
            }

            if (!CanRunCommand()) return ResultHelper.Fail(-1, $"You must run this command as an administrator");

            var appNameWidth = Math.Max(18, appList.Max(app => app.Name?.Length ?? 0));
            var downloadedFileWidth = Math.Max(30, appList.Max(app => app.DownloadedFile?.Length ?? 0));
            const int elapsedWidth = 16;

            // print header ┌, ┐, └, or ┘
            ConsoleHelper.WriteWarning($"{appList.Count} apps to download to {DownloadsDirectory}");
            ConsoleHelper.WriteWarning(FormatDownloadTableBorder('┌', '┬', '┐', appNameWidth, downloadedFileWidth, elapsedWidth));
            ConsoleHelper.WriteWarning(FormatDownloadTableRow("App name", "Downloaded file", "(hh:mm:ss.ff)", appNameWidth, downloadedFileWidth, elapsedWidth));
            ConsoleHelper.WriteWarning(FormatDownloadTableBorder('├', '┼', '┤', appNameWidth, downloadedFileWidth, elapsedWidth));

            string webDownloadedFile = string.Empty;
            ResultHelper lastResult = ResultHelper.Success();
            try
            {
                foreach (var app in appList)
                {
                    webDownloadedFile = app.WebDownloadFile!;

                    var stopWatch = new Stopwatch();
                    stopWatch.Start();
                    // download app
                    var result = DownloadApp(app);
                    lastResult = result;

                    stopWatch.Stop();

                    if (result.IsSuccess())
                    {
                        ConsoleHelper.WriteLine(
                            FormatDownloadTableRow(app.Name, app.DownloadedFile, stopWatch.Elapsed.ToString("hh\\:mm\\:ss\\.ff"), appNameWidth, downloadedFileWidth, elapsedWidth),
                            ConsoleColor.Green);
                    }
                    else
                    {
                        ConsoleHelper.WriteError($" Failed to download {app.WebDownloadFile} to {app.DownloadedFile}");
                        Console.WriteLine($"Return: {result.GetFirstOutput()}");
                        ConsoleHelper.WriteLine(
                            FormatDownloadTableRow(app.Name, app.DownloadedFile, stopWatch.Elapsed.ToString("hh\\:mm\\:ss\\.ff"), appNameWidth, downloadedFileWidth, elapsedWidth),
                            ConsoleColor.Red);
                    }

                }
            }
            catch (Exception ex)
            {
                var errorMessage = $"Failed to download {webDownloadedFile} to {DownloadsDirectory}. {ex.Message}";
                Console.WriteLine(errorMessage);
                return ResultHelper.Fail(-1, errorMessage);
            }

            ConsoleHelper.WriteWarning(FormatDownloadTableBorder('└', '┴', '┘', appNameWidth, downloadedFileWidth, elapsedWidth));
            Console.WriteLine();

            // If any download failed, return the last failure result
            if (lastResult != null && !lastResult.IsSuccess())
            {
                return lastResult;
            }

            return ResultHelper.Success();
        }

        internal static string FormatDownloadTableRow(
            string? appName,
            string? downloadedFile,
            string elapsed,
            int appNameWidth,
            int downloadedFileWidth,
            int elapsedWidth)
        {
            return $"│ {(appName ?? string.Empty).PadRight(appNameWidth)} │ {(downloadedFile ?? string.Empty).PadRight(downloadedFileWidth)} │ {elapsed.PadRight(elapsedWidth)} │";
        }

        private static string FormatDownloadTableBorder(
            char left,
            char separator,
            char right,
            int appNameWidth,
            int downloadedFileWidth,
            int elapsedWidth)
        {
            return $"{left}{new string('─', appNameWidth + 2)}{separator}{new string('─', downloadedFileWidth + 2)}{separator}{new string('─', elapsedWidth + 2)}{right}";
        }

        private static ResultHelper DownloadApp(NbuildApp nbuildApp)
        {
            if (nbuildApp == null || string.IsNullOrEmpty(nbuildApp.WebDownloadFile))
            {
                return ResultHelper.Fail(-1, $"WebDownloadFile is invalid");
            }

            var fileName = $"{DownloadsDirectory}\\{nbuildApp.DownloadedFile}";

            // *** Important **
            // Set trusted Host and extension.  This assumes that due diligence has been done to ensure the file is safe to download
            Nfile.SetTrustedHosts(new List<string> { new Uri(nbuildApp.WebDownloadFile).Host });
            var extension = Path.GetExtension(new Uri(nbuildApp.WebDownloadFile).AbsolutePath);
            Nfile.SetAllowedExtensions(new List<string> { extension });

            if (Verbose)
            {
                ConsoleHelper.WriteVerbose($"Downloading URL: {nbuildApp.WebDownloadFile} -> {fileName}");
            }

            try
            {
                var result = Task.Run(async () => await DownloadFileAsync(nbuildApp.WebDownloadFile, fileName)).Result;

                if (result.DigitallySigned)
                {
                    if (Verbose)
                    {
                        ConsoleHelper.WriteWarning($" {fileName} is signed");
                    }
                }
                else if (Verbose)
                {
                    // Unsigned archives are allowed; report their status without treating it as a download failure.
                    ConsoleHelper.WriteWarning($" {fileName} is not signed");
                }

                // If the unauthenticated download failed, attempt GitHub authenticated fallback
                if (!result.IsSuccess())
                {
                    try
                    {
                        var uri = new Uri(nbuildApp.WebDownloadFile);
                        if (uri.Host.Contains("github.com", StringComparison.OrdinalIgnoreCase))
                        {
                            var token = Environment.GetEnvironmentVariable("API_GITHUB_KEY") ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN");
                            if (!string.IsNullOrEmpty(token))
                            {
                                var parts = uri.AbsolutePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                                if (parts.Length >= 5)
                                {
                                    var owner = parts[0];
                                    var repoName = parts[1];
                                    var releasesIdx = Array.IndexOf(parts, "releases");
                                    if (releasesIdx >= 0 && parts.Length > releasesIdx + 2)
                                    {
                                        var tag = parts[releasesIdx + 2];
                                        var assetName = (parts.Length > releasesIdx + 3) ? parts[releasesIdx + 3] : Path.GetFileName(uri.AbsolutePath);
                                        var repo = $"{owner}/{repoName}";
                                        var downloadFolder = Path.GetDirectoryName(fileName) ?? DownloadsDirectory;

                                        var factory = ReleaseServiceFactory ?? (r => new ReleaseServiceAdapter(r));
                                        var releaseService = factory(repo);

                                        var response = Task.Run(async () => await releaseService.DownloadAssetByName(tag, assetName, downloadFolder)).Result;
                                        if (response != null && response.IsSuccessStatusCode)
                                        {
                                            if (Verbose) ConsoleHelper.WriteVerbose($"Authenticated download saved to: {fileName}");
                                            return ResultHelper.Success();
                                        }
                                        else
                                        {
                                            if (Verbose)
                                            {
                                                var status = response == null ? "no response" : response.StatusCode.ToString();
                                                ConsoleHelper.WriteVerbose($"Authenticated download failed: {status}");
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        if (Verbose) ConsoleHelper.WriteVerbose($"Authenticated fallback failed: {e}");
                    }
                }

                return result.IsSuccess()
                    ? result
                    : ResultHelper.Fail(-1, GetDownloadFailureMessage(result, nbuildApp, fileName));
            }
            catch (AggregateException aggEx)
            {
                var ex = aggEx.Flatten().InnerException ?? aggEx;
                
                // Try GitHub authenticated fallback first (before checking for 404)
                var uri = new Uri(nbuildApp.WebDownloadFile);
                var fb = TryGithubFallback(uri, fileName, ex);
                if (fb != null) return fb;
                
                // Check if this is a 404 (version not found) error
                if (ex.Message.Contains("404") || ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
                {
                    ConsoleHelper.WriteError($"Installation of {nbuildApp.Name} version {nbuildApp.Version} is not found");
                    if (Verbose) ConsoleHelper.WriteVerbose($"404 - Version not available: {nbuildApp.Version}");
                    return ResultHelper.Fail(-1, $"Installation of {nbuildApp.Name} version {nbuildApp.Version} is not found");
                }

                if (Verbose)
                {
                    ConsoleHelper.WriteVerbose($"Download failed for URL: {nbuildApp.WebDownloadFile}");
                    ConsoleHelper.WriteVerbose($"Exception: {ex}");
                }
                return ResultHelper.Fail(-1, ex.Message);
            }
            catch (Exception ex)
            {
                // Try GitHub authenticated fallback first (before checking for 404)
                var uri = new Uri(nbuildApp.WebDownloadFile);
                var fb = TryGithubFallback(uri, fileName, ex);
                if (fb != null) return fb;
                
                // Check if this is a 404 (version not found) error
                if (ex.Message.Contains("404") || ex.Message.Contains("not found", StringComparison.OrdinalIgnoreCase))
                {
                    ConsoleHelper.WriteError($"Installation of {nbuildApp.Name} version {nbuildApp.Version} is not found");
                    if (Verbose) ConsoleHelper.WriteVerbose($"404 - Version not available: {nbuildApp.Version}");
                    return ResultHelper.Fail(-1, $"Installation of {nbuildApp.Name} version {nbuildApp.Version} is not found");
                }

                if (Verbose)
                {
                    ConsoleHelper.WriteVerbose($"Download failed for URL: {nbuildApp.WebDownloadFile}");
                    ConsoleHelper.WriteVerbose($"Exception: {ex}");
                }
                return ResultHelper.Fail(-1, ex.Message);
            }

            // local fallback function: if URL is github release and token exists, try authenticated download via GitHubRelease library
            ResultHelper? TryGithubFallback(Uri uri, string destFile, Exception originalEx)
            {
                try
                {
                    if (!uri.Host.Contains("github.com", StringComparison.OrdinalIgnoreCase)) return null;

                    // quick token check - ReleaseService will also use the central Credentials logic
                    var token = Environment.GetEnvironmentVariable("API_GITHUB_KEY") ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN");
                    if (string.IsNullOrEmpty(token)) return null;

                    // parse owner, repo, tag and asset name from the releases/download URL
                    var parts = uri.AbsolutePath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length < 5) return null; // expected: owner/repo/releases/download/tag/asset
                    var owner = parts[0];
                    var repoName = parts[1];
                    var releasesIdx = Array.IndexOf(parts, "releases");
                    if (releasesIdx < 0 || parts.Length <= releasesIdx + 2) return null;
                    var tag = parts[releasesIdx + 2];
                    var assetName = (parts.Length > releasesIdx + 3) ? parts[releasesIdx + 3] : Path.GetFileName(uri.AbsolutePath);

                    if (Verbose) ConsoleHelper.WriteVerbose($"Attempting authenticated GitHub API download (via ReleaseService) for {owner}/{repoName} tag {tag} asset {assetName}");

                    var repo = $"{owner}/{repoName}";
                    var downloadFolder = Path.GetDirectoryName(destFile) ?? DownloadsDirectory;

                    // create the release service via factory (tests can override)
                    var factory = ReleaseServiceFactory ?? (r => new ReleaseServiceAdapter(r));
                    var releaseService = factory(repo);

                    var response = Task.Run(async () => await releaseService.DownloadAssetByName(tag, assetName, downloadFolder)).Result;

                    if (response != null && response.IsSuccessStatusCode)
                    {
                        if (Verbose) ConsoleHelper.WriteVerbose($"Authenticated download saved to: {destFile}");
                        return ResultHelper.Success();
                    }
                    else
                    {
                        if (Verbose)
                        {
                            var status = response == null ? "no response" : response.StatusCode.ToString();
                            ConsoleHelper.WriteVerbose($"Authenticated download failed: {status}");
                        }
                        return null;
                    }
                }
                catch (Exception e)
                {
                    if (Verbose) ConsoleHelper.WriteVerbose($"Authenticated fallback failed: {e}");
                    return null;
                }
            }

            // end of DownloadApp try/catch - result already returned or failure returned above
        }

        private static string GetDownloadFailureMessage(ResultDownload result, NbuildApp app, string fileName)
        {
            var details = result.GetFirstOutput();
            if (string.IsNullOrWhiteSpace(details))
            {
                details = "The downloader did not provide an error message.";
            }

            var signatureStatus = result.DigitallySigned ? "signed" : "not digitally signed";
            return $"Failed to download {app.WebDownloadFile} to {fileName} ({signatureStatus}). {details}";
        }

        private static ResultHelper Install(NbuildApp nbuildApp, bool verbose = false)
        {
            Verbose = verbose;

            if (string.IsNullOrEmpty(nbuildApp.DownloadedFile) ||
                string.IsNullOrEmpty(nbuildApp.WebDownloadFile) ||
                string.IsNullOrEmpty(nbuildApp.Version) ||
                string.IsNullOrEmpty(nbuildApp.Name) ||
                string.IsNullOrEmpty(nbuildApp.InstallCommand) ||
                string.IsNullOrEmpty(nbuildApp.InstallArgs) ||
                string.IsNullOrEmpty(nbuildApp.InstallPath) ||
                string.IsNullOrEmpty(nbuildApp.AppFileName)
                )
            {
                return ResultHelper.Fail(-1, $"Invalid json input");
            }

            if (!Directory.Exists(DownloadsDirectory)) Directory.CreateDirectory(DownloadsDirectory);

            if (IsAppVersionGreaterOrEqual(nbuildApp))
            {
                if (nbuildApp.AddToPath == true)
                {
                    PathManager.AddAppInstallPathToEnvironmentPath(nbuildApp.InstallPath);
                }

                ConsoleHelper.WriteWarning($"{nbuildApp.Name} {GetAppFileVersion(nbuildApp)} already installed.");
                return ResultHelper.Success();
            }

            ConsoleHelper.WriteWarning($" Downloading {nbuildApp.Name} {nbuildApp.Version}");
            var result = DownloadApp(nbuildApp);

            if (result.IsSuccess())
            {
                ConsoleHelper.WriteWarning($"{nbuildApp.Name} {nbuildApp.Version} downloaded.");

                // Install the Downloaded file
                ConsoleHelper.WriteWarning($" Installing {nbuildApp.Name} {nbuildApp.Version}");
                
                var process = new Process
                {
                    StartInfo =
                    {
                        WorkingDirectory = DownloadsDirectory,
                        FileName = $"{nbuildApp.InstallCommand}",
                        Arguments = nbuildApp.InstallArgs,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false
                    }
                };

                // Update the filename to the full path of executable in the PATH environment variable
                process.StartInfo.FileName = FileMappins.GetFullPathOfFile(process.StartInfo.FileName);

                if (Verbose)
                {
                    ConsoleHelper.WriteVerbose($" Working Directory: {process.StartInfo.WorkingDirectory}");
                    ConsoleHelper.WriteVerbose($" FileName: {process.StartInfo.FileName}");
                    ConsoleHelper.WriteVerbose($" Arguments: {process.StartInfo.Arguments}");

                    ConsoleHelper.WriteVerbose($" Calling process.LockStart(Verbose)");
                }

                var resultInstall = process.LockStart(Verbose);
                if (resultInstall.IsSuccess())
                {
                    if (nbuildApp.AddToPath == true)
                    {
                        PathManager.AddAppInstallPathToEnvironmentPath(nbuildApp.InstallPath);
                    }

                    // Check if the app was installed successfully
                    return SuccessfullInstall(nbuildApp, resultInstall);
                }
                else
                {
                    // installer failed
                    ConsoleHelper.WriteError($"{nbuildApp.Name} {nbuildApp.Version} failed to install: {resultInstall.Code}");
                    if (Verbose) DisplayCodeAndOutput(resultInstall);
                    // print resultInstall.Output
                    foreach (var item in resultInstall.Output)
                    {
                        ConsoleHelper.WriteLine(item.ToString());
                    }
                    return ResultHelper.Fail(resultInstall.Code, $"Failed to install {nbuildApp.Name} {nbuildApp.Version}");
                }
            }
            else
            {
                var message = $"Failed to download {nbuildApp.WebDownloadFile} to {nbuildApp.DownloadedFile}. {result.GetFirstOutput()}";
                ConsoleHelper.WriteError(message);
                return ResultHelper.Fail(-1, message);
            }
        }


        private static bool IsFileHashEqual(string? filePath, string? storedHash)
        {
            // return false if file does not exist
            if (!File.Exists(filePath))
            {
                return false;
            }
            var computedHashString = FileHashString(filePath);
            return computedHashString.Equals(storedHash, StringComparison.InvariantCultureIgnoreCase);
        }

        private static string FileHashString(string? filePath)
        {
            using var sha256 = SHA256.Create();
            using var stream = File.OpenRead(filePath!);
            var computedHash = sha256.ComputeHash(stream);
            return Convert.ToHexStringLower(computedHash);
        }

        private static ResultHelper SuccessfullInstall(NbuildApp nbuildApp, ResultHelper result)
        {
            var installedVersion = GetAppFileVersion(nbuildApp);
            var displayVersion = string.IsNullOrEmpty(installedVersion)
                ? nbuildApp.Version
                : installedVersion;

            if (result.Code == MsiReturnCodeRestartRequired)
            {
                ConsoleHelper.WriteWarning($"{nbuildApp.Name} {nbuildApp.Version} installed.  Restart Required");
                result.Code = 0;
                return result;
            }

            if (File.Exists(nbuildApp.AppFileName))
            {
                var computedHash = FileHashString(nbuildApp.AppFileName);
                ConsoleHelper.WriteWarning($"SHA-256 for {nbuildApp.AppFileName}: {computedHash}");

                if (!string.IsNullOrEmpty(nbuildApp.StoredHash) &&
                    !computedHash.Equals(nbuildApp.StoredHash, StringComparison.InvariantCultureIgnoreCase))
                {
                    ConsoleHelper.WriteError($"{nbuildApp.Name} {nbuildApp.Version} installed, but file hash does not match.");
                    return ResultHelper.Fail(-1, $"File hash does not match for {nbuildApp.AppFileName}");
                }
            }

            ConsoleHelper.WriteSuccess($"{nbuildApp.Name} {displayVersion} installed.");
            return ResultHelper.Success();
        }

        private static void DisplayCodeAndOutput(ResultHelper result)
        {
            ConsoleHelper.WriteWarning($"Code: {result.Code}");
            foreach (var output in result.Output)
            {
                ConsoleHelper.WriteWarning($"Output: {output}");
            }
        }

        private static ResultHelper Uninstall(NbuildApp nbuildApp, bool force = false)
        {
            if (string.IsNullOrEmpty(nbuildApp.DownloadedFile) ||
                string.IsNullOrEmpty(nbuildApp.WebDownloadFile) ||
                string.IsNullOrEmpty(nbuildApp.Version) ||
                string.IsNullOrEmpty(nbuildApp.Name) ||
                string.IsNullOrEmpty(nbuildApp.InstallCommand) ||
                string.IsNullOrEmpty(nbuildApp.InstallArgs) ||
                string.IsNullOrEmpty(nbuildApp.UninstallCommand) ||
                string.IsNullOrEmpty(nbuildApp.UninstallArgs) ||
                string.IsNullOrEmpty(nbuildApp.InstallPath) ||
                string.IsNullOrEmpty(nbuildApp.AppFileName)
                )
            {
                return ResultHelper.Fail(-1, $"Invalid json input");
            }

            // Uninstall based on the installed file/path, not the version pinned in apps.yaml.
            if (!force && !IsAppInstalled(nbuildApp))
            {
                ConsoleHelper.WriteWarning($"{nbuildApp.Name} not installed.");
                return ResultHelper.Success();
            }

            var installedVersion = GetAppFileVersion(nbuildApp) ?? "installed";

            // Uninstall the app
            var process = new Process
            {
                StartInfo =
                    {
                        WorkingDirectory = DownloadsDirectory,
                        FileName = $"{nbuildApp.UninstallCommand}",
                        Arguments = nbuildApp.UninstallArgs,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false
                    }
            };

            // Update the filename to the full path of executable in the PATH environment variable
            process.StartInfo.FileName = FileMappins.GetFullPathOfFile(process.StartInfo.FileName);

            ConsoleHelper.WriteWarning($"Uninstalling {nbuildApp.Name} {installedVersion}");
            if (Verbose) ConsoleHelper.WriteVerbose($"Working Directory: {process.StartInfo.WorkingDirectory}");
            if (Verbose) ConsoleHelper.WriteVerbose($"FileName: {process.StartInfo.FileName}");
            if (Verbose) ConsoleHelper.WriteVerbose($"Arguments: {process.StartInfo.Arguments}");

            if (Verbose) ConsoleHelper.WriteVerbose($"Calling process.LockStart(Verbose)");
            var result = process.LockStart(Verbose);
            if (result.IsSuccess())

            {
                // remove the app install path from the system PATH environment variable
                if (nbuildApp.AddToPath == true)
                {
                    PathManager.RemovePath(nbuildApp.InstallPath!);
                }

                ConsoleHelper.WriteSuccess($"{nbuildApp.Name} {installedVersion} Uninstalled.");
                return ResultHelper.Success();
            }
            else
            {
                ConsoleHelper.WriteError($"{nbuildApp.Name} {nbuildApp.Version} failed to Uninstall: {result.Code}");
                DisplayCodeAndOutput(result);
                return ResultHelper.Fail(result.Code, $"Failed to Uninstall {nbuildApp.Name} {nbuildApp.Version}");
            }
        }

        private static string? GetAppFileVersion(NbuildApp nbuildApp)
        {
            try
            {
                FileVersionInfo fileVersionInfo = FileVersionInfo.GetVersionInfo(nbuildApp.AppFileName!);

                // return file Version as combined string of all parts : major, minor, build, patch
                var fileVersion = fileVersionInfo != null
                    && !(fileVersionInfo.FileMajorPart == 0 &&
                         fileVersionInfo.FileMinorPart == 0 &&
                         fileVersionInfo.FileBuildPart == 0 &&
                         fileVersionInfo.FilePrivatePart == 0)
                    ? $"{fileVersionInfo.FileMajorPart}.{fileVersionInfo.FileMinorPart}.{fileVersionInfo.FileBuildPart}.{fileVersionInfo.FilePrivatePart}"
                    : null;

                if (fileVersion != null)
                {
                    return fileVersion;
                }

                return IsFileHashEqual(nbuildApp.AppFileName, nbuildApp.StoredHash)
                    ? nbuildApp.Version
                    : null;
            }
            catch (Exception ex)
            {
                if (Verbose) ConsoleHelper.WriteError($"{nbuildApp.Name} {nbuildApp.Version} failed to get file version: {ex.Message}");
                return null;
            }
        }

        private static bool IsAppInstalled(NbuildApp nbuildApp)
        {
            return (!string.IsNullOrEmpty(nbuildApp.AppFileName) && File.Exists(nbuildApp.AppFileName)) ||
                   (!string.IsNullOrEmpty(nbuildApp.InstallPath) && Directory.Exists(nbuildApp.InstallPath));
        }

        internal static bool IsAppVersionGreaterOrEqual(NbuildApp nbuildApp, bool equal = false)
        {
            var currentVersion = GetAppFileVersion(nbuildApp);
            var versionGreater = false;
            var hashMatch = IsFileHashEqual(nbuildApp.AppFileName, nbuildApp.StoredHash);

            if (Verbose)
            {
                ConsoleHelper.WriteVerbose($"[VERSION CHECK] App: {nbuildApp.Name}, Requested Version: {nbuildApp.Version}, Installed: {currentVersion}");
            }

            if (currentVersion == null)
            {
                versionGreater = false;
            }
            else
            {
                if (Verbose) ConsoleHelper.WriteVerbose($"{nbuildApp.Name} {nbuildApp.Version} current version: {currentVersion}");

                if (!Version.TryParse(currentVersion, out Version? currentVersionParsed)) return false;

                if (!Version.TryParse(nbuildApp.Version, out Version? versionParsed)) return false;
                versionGreater = currentVersionParsed >= versionParsed;
                
                if (Verbose)
                {
                    ConsoleHelper.WriteVerbose($"[VERSION COMPARE] {currentVersionParsed} >= {versionParsed} = {versionGreater}");
                }
            }

            return versionGreater || hashMatch;
            //return currentVersionParsed >= versionParsed;
        }

        private static bool IsAppVersionEqual(NbuildApp nbuildApp)
        {
            var currentVersion = GetAppFileVersion(nbuildApp);
            if (currentVersion == null)
            {
                return false;
            }

            if (Verbose) ConsoleHelper.WriteVerbose($"{nbuildApp.Name} {nbuildApp.Version} current version: {currentVersion}");

            if (!Version.TryParse(currentVersion, out Version? currentVersionParsed)) return false;

            if (!Version.TryParse(nbuildApp.Version, out Version? versionParsed)) return false;

            return currentVersionParsed == versionParsed;
        }

        private static bool IsUpdateRequired(
            NbuildApp app,
            string? installedVersion,
            string? targetVersion = null,
            bool checkHash = true)
        {
            if (checkHash && IsFileHashEqual(app.AppFileName, app.StoredHash))
            {
                return false;
            }

            if (string.IsNullOrEmpty(installedVersion))
            {
                return true;
            }

            if (!Version.TryParse(installedVersion, out var current) ||
                !Version.TryParse(targetVersion ?? app.Version, out var target))
            {
                return true;
            }

            return current < target;
        }

        private static HttpClient CreateLatestVersionClient()
        {
            var client = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("sdo-tool-update");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return client;
        }

        private static bool TryGetLatestVersion(
            NbuildApp app,
            out string? latestVersion,
            out string? latestUrl,
            out string error)
        {
            latestVersion = null;
            latestUrl = null;
            error = string.Empty;

            if (!Uri.TryCreate(app.WebDownloadFile, UriKind.Absolute, out var downloadUri))
            {
                error = $"Latest version discovery requires an absolute download URL. App '{app.Name}' has no supported release URL.";
                return false;
            }

            var discoveryUri = downloadUri;
            if (!string.IsNullOrWhiteSpace(app.LatestVersionUrl) &&
                !Uri.TryCreate(app.LatestVersionUrl, UriKind.Absolute, out discoveryUri))
            {
                error = $"Latest version discovery URL for '{app.Name}' is not a valid absolute URL.";
                return false;
            }

            if (string.Equals(
                    app.LatestVersionStrategy,
                    "mongodb-download-page",
                    StringComparison.OrdinalIgnoreCase))
            {
                return TryGetLatestMongoDbVersion(
                    app,
                    discoveryUri,
                    out latestVersion,
                    out latestUrl,
                    out error);
            }

            if (string.Equals(
                    app.LatestVersionStrategy,
                    "docker-appcast",
                    StringComparison.OrdinalIgnoreCase))
            {
                return TryGetLatestDockerVersion(
                    app,
                    discoveryUri,
                    out latestVersion,
                    out latestUrl,
                    out error);
            }

            if (string.Equals(
                    app.LatestVersionStrategy,
                    "go-downloads",
                    StringComparison.OrdinalIgnoreCase))
            {
                return TryGetLatestJsonVersion(
                    app,
                    discoveryUri,
                    "Go downloads",
                    TryExtractLatestGoVersion,
                    out latestVersion,
                    out latestUrl,
                    out error);
            }

            if (string.Equals(
                    app.LatestVersionStrategy,
                    "node-downloads",
                    StringComparison.OrdinalIgnoreCase))
            {
                return TryGetLatestJsonVersion(
                    app,
                    discoveryUri,
                    "Node.js downloads",
                    TryExtractLatestNodeVersion,
                    out latestVersion,
                    out latestUrl,
                    out error);
            }

            return discoveryUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                ? TryGetLatestGitHubVersion(app, discoveryUri, out latestVersion, out latestUrl, out error)
                : TryGetLatestDownloadVersion(app, downloadUri, out latestVersion, out latestUrl, out error);
        }

        internal static bool TryParseGitHubRepository(string? url, out string? repository)
        {
            repository = null;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                !uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var releasesIndex = Array.FindIndex(segments, segment =>
                segment.Equals("releases", StringComparison.OrdinalIgnoreCase));
            var isTaggedDownload = releasesIndex >= 0 &&
                releasesIndex + 2 < segments.Length &&
                segments[releasesIndex + 1].Equals("download", StringComparison.OrdinalIgnoreCase);
            var isLatestDownload = releasesIndex >= 0 &&
                releasesIndex + 3 < segments.Length &&
                segments[releasesIndex + 1].Equals("latest", StringComparison.OrdinalIgnoreCase) &&
                segments[releasesIndex + 2].Equals("download", StringComparison.OrdinalIgnoreCase);

            if (segments.Length < 2 ||
                (releasesIndex >= 0 && !isTaggedDownload && !isLatestDownload))
            {
                return false;
            }

            repository = $"{segments[0]}/{segments[1]}";
            return true;
        }

        internal static bool TryExtractVersion(string? value, out string version)
        {
            var versionMatch = System.Text.RegularExpressions.Regex.Match(
                value?.Trim('"') ?? string.Empty,
                @"(?<!Version\))\d+(?:\.\d+){1,3}");
            version = versionMatch.Success ? versionMatch.Value : string.Empty;
            return version.Length > 0;
        }

        private static bool TryGetLatestGitHubVersion(
            NbuildApp app,
            Uri discoveryUri,
            out string? latestVersion,
            out string? latestUrl,
            out string error)
        {
            latestVersion = null;
            latestUrl = null;
            error = string.Empty;

            if (!TryParseGitHubRepository(discoveryUri.AbsoluteUri, out var repository))
            {
                error = $"Could not determine the GitHub repository from the download URL for '{app.Name}'.";
                return false;
            }

            var useGitHubTags = string.Equals(
                app.LatestVersionStrategy,
                "github-tags",
                StringComparison.OrdinalIgnoreCase);
            var endpoint = useGitHubTags
                ? $"https://api.github.com/repos/{repository}/tags?per_page=100"
                : $"https://api.github.com/repos/{repository}/releases/latest";
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                var githubToken = Credentials.GetTokenOrDefault();
                if (!string.IsNullOrWhiteSpace(githubToken))
                {
                    request.Headers.TryAddWithoutValidation(
                        "Authorization",
                        $"Bearer {githubToken}");
                }

                using var response = LatestVersionClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                {
                    error = $"Failed to discover the latest version for '{app.Name}' from GitHub ({(int)response.StatusCode} {response.ReasonPhrase}).";
                    return false;
                }

                using var document = JsonDocument.Parse(response.Content.ReadAsStringAsync().GetAwaiter().GetResult());
                var tag = useGitHubTags
                    ? FindLatestStableTag(document.RootElement)
                    : document.RootElement.TryGetProperty("tag_name", out var tagProperty)
                        ? tagProperty.GetString()
                        : null;
                if (string.IsNullOrWhiteSpace(tag))
                {
                    error = $"GitHub did not return a stable release tag for '{app.Name}'.";
                    return false;
                }

                if (!TryExtractVersion(tag, out var parsedVersion))
                {
                    error = $"GitHub release tag '{tag}' for '{app.Name}' does not contain a supported version.";
                    return false;
                }

                latestVersion = parsedVersion;
                latestUrl = ReplaceAppVersion(app.WebDownloadFile, app.Version, parsedVersion);
                return true;
            }
            catch (HttpRequestException ex)
            {
                error = $"Failed to discover the latest version for '{app.Name}': {ex.Message}";
                return false;
            }
            catch (JsonException ex)
            {
                error = $"Failed to parse the latest version for '{app.Name}': {ex.Message}";
                return false;
            }
        }

        private static string? FindLatestStableTag(JsonElement tags)
        {
            if (tags.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            return tags.EnumerateArray()
                .Select(tag => tag.TryGetProperty("name", out var name) ? name.GetString() : null)
                .Where(name => TryExtractStableTagVersion(name, out _))
                .OrderByDescending(name =>
                {
                    TryExtractStableTagVersion(name, out var version);
                    return version;
                })
                .FirstOrDefault();
        }

        private static bool TryExtractStableTagVersion(string? tag, out Version version)
        {
            version = new Version();
            if (string.IsNullOrWhiteSpace(tag) ||
                tag.Contains('-', StringComparison.Ordinal))
            {
                return false;
            }

            var value = tag.TrimStart('v', 'V');
            if (Version.TryParse(value, out var parsedVersion) && parsedVersion != null)
            {
                version = parsedVersion;
                return true;
            }

            return false;
        }

        private static bool TryGetLatestDownloadVersion(
            NbuildApp app,
            Uri downloadUri,
            out string? latestVersion,
            out string? latestUrl,
            out string error)
        {
            latestVersion = null;
            latestUrl = null;
            error = string.Empty;

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Head, downloadUri);
                using var response = LatestVersionClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                {
                    error = $"Failed to discover the latest version for '{app.Name}' ({(int)response.StatusCode} {response.ReasonPhrase}).";
                    return false;
                }

                var fileName = response.Content.Headers.ContentDisposition?.FileNameStar
                    ?? response.Content.Headers.ContentDisposition?.FileName
                    ?? response.RequestMessage?.RequestUri?.Segments.LastOrDefault();
                if (!TryExtractVersion(fileName, out var parsedVersion))
                {
                    error = $"The download URL for '{app.Name}' did not identify a supported latest version.";
                    return false;
                }

                latestVersion = parsedVersion;
                latestUrl = app.WebDownloadFile;
                return true;
            }
            catch (HttpRequestException ex)
            {
                error = $"Failed to discover the latest version for '{app.Name}': {ex.Message}";
                return false;
            }
        }

        private static bool TryGetLatestMongoDbVersion(
            NbuildApp app,
            Uri discoveryUri,
            out string? latestVersion,
            out string? latestUrl,
            out string error)
        {
            latestVersion = null;
            latestUrl = null;
            error = string.Empty;

            try
            {
                using var response = LatestVersionClient.GetAsync(
                    discoveryUri,
                    HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                {
                    error = $"Failed to discover the latest version for '{app.Name}' ({(int)response.StatusCode} {response.ReasonPhrase}).";
                    return false;
                }

                var page = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (!TryExtractMongoDbCurrentVersion(page, out var parsedVersion))
                {
                    error = $"The MongoDB download page did not identify a supported latest version.";
                    return false;
                }

                latestVersion = parsedVersion;
                latestUrl = ReplaceAppVersion(app.WebDownloadFile, app.Version, parsedVersion);
                return true;
            }
            catch (HttpRequestException ex)
            {
                error = $"Failed to discover the latest version for '{app.Name}': {ex.Message}";
                return false;
            }
        }

        internal static bool TryExtractMongoDbCurrentVersion(string? page, out string version)
        {
            var versionMatch = System.Text.RegularExpressions.Regex.Match(
                page ?? string.Empty,
                @"(?<version>\d+\.\d+\.\d+)\s*\(current\)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            version = versionMatch.Groups["version"].Value;
            return version.Length > 0;
        }

        private delegate bool TryExtractJsonVersion(string feed, out string version);

        private static bool TryGetLatestJsonVersion(
            NbuildApp app,
            Uri discoveryUri,
            string feedName,
            TryExtractJsonVersion tryExtractVersion,
            out string? latestVersion,
            out string? latestUrl,
            out string error)
        {
            latestVersion = null;
            latestUrl = null;
            error = string.Empty;

            try
            {
                using var response = LatestVersionClient.GetAsync(
                    discoveryUri,
                    HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                {
                    error = $"Failed to discover the latest version for '{app.Name}' ({(int)response.StatusCode} {response.ReasonPhrase}).";
                    return false;
                }

                if (!tryExtractVersion(
                        response.Content.ReadAsStringAsync().GetAwaiter().GetResult(),
                        out var parsedVersion))
                {
                    error = $"The {feedName} feed did not identify a supported stable version.";
                    return false;
                }

                latestVersion = parsedVersion;
                latestUrl = ReplaceAppVersion(app.WebDownloadFile, app.Version, parsedVersion);
                return true;
            }
            catch (HttpRequestException ex)
            {
                error = $"Failed to discover the latest version for '{app.Name}': {ex.Message}";
                return false;
            }
            catch (JsonException ex)
            {
                error = $"Failed to parse the latest version for '{app.Name}': {ex.Message}";
                return false;
            }
        }

        internal static bool TryExtractLatestGoVersion(string feed, out string version)
        {
            version = string.Empty;
            using var document = JsonDocument.Parse(feed);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            Version? latest = null;
            foreach (var release in document.RootElement.EnumerateArray())
            {
                if (release.ValueKind != JsonValueKind.Object ||
                    !release.TryGetProperty("stable", out var stable) ||
                    stable.ValueKind != JsonValueKind.True ||
                    !release.TryGetProperty("version", out var versionProperty) ||
                    versionProperty.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var match = Regex.Match(versionProperty.GetString() ?? string.Empty, @"^go(?<version>\d+\.\d+(?:\.\d+)?)$");
                if (match.Success &&
                    Version.TryParse(match.Groups["version"].Value, out var candidate) &&
                    (latest == null || candidate > latest))
                {
                    latest = candidate;
                    version = match.Groups["version"].Value;
                }
            }

            return latest != null;
        }

        internal static bool TryExtractLatestNodeVersion(string feed, out string version)
        {
            version = string.Empty;
            using var document = JsonDocument.Parse(feed);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            Version? latest = null;
            foreach (var release in document.RootElement.EnumerateArray())
            {
                if (release.ValueKind != JsonValueKind.Object ||
                    !release.TryGetProperty("version", out var versionProperty) ||
                    versionProperty.ValueKind != JsonValueKind.String ||
                    !release.TryGetProperty("files", out var files) ||
                    files.ValueKind != JsonValueKind.Array ||
                    !files.EnumerateArray().Any(file =>
                        file.ValueKind == JsonValueKind.String &&
                        file.GetString() == "win-x64-zip"))
                {
                    continue;
                }

                var match = Regex.Match(versionProperty.GetString() ?? string.Empty, @"^v(?<version>\d+\.\d+\.\d+)$");
                if (match.Success &&
                    Version.TryParse(match.Groups["version"].Value, out var candidate) &&
                    (latest == null || candidate > latest))
                {
                    latest = candidate;
                    version = match.Groups["version"].Value;
                }
            }

            return latest != null;
        }

        private static bool TryGetLatestDockerVersion(
            NbuildApp app,
            Uri discoveryUri,
            out string? latestVersion,
            out string? latestUrl,
            out string error)
        {
            latestVersion = null;
            latestUrl = null;
            error = string.Empty;

            try
            {
                using var response = LatestVersionClient.GetAsync(
                    discoveryUri,
                    HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
                if (!response.IsSuccessStatusCode)
                {
                    error = $"Failed to discover the latest version for '{app.Name}' ({(int)response.StatusCode} {response.ReasonPhrase}).";
                    return false;
                }

                if (!TryExtractDockerAppcastVersion(
                        response.Content.ReadAsStringAsync().GetAwaiter().GetResult(),
                        out var parsedVersion,
                        out var downloadUrl))
                {
                    error = $"The Docker appcast did not identify a supported latest version.";
                    return false;
                }

                latestVersion = parsedVersion;
                latestUrl = downloadUrl ??
                    ReplaceAppVersion(app.WebDownloadFile, app.Version, parsedVersion);
                return true;
            }
            catch (HttpRequestException ex)
            {
                error = $"Failed to discover the latest version for '{app.Name}': {ex.Message}";
                return false;
            }
            catch (System.Xml.XmlException ex)
            {
                error = $"Failed to parse the latest version for '{app.Name}': {ex.Message}";
                return false;
            }
        }

        internal static bool TryExtractDockerAppcastVersion(
            string? appcast,
            out string version,
            out string? downloadUrl)
        {
            var document = System.Xml.Linq.XDocument.Parse(appcast ?? string.Empty);
            var enclosure = document.Descendants("enclosure")
                .FirstOrDefault(element => element.Attributes()
                    .Any(attribute => attribute.Name.LocalName == "shortVersionString"));
            var versionValue = enclosure?.Attributes()
                .FirstOrDefault(attribute => attribute.Name.LocalName == "shortVersionString")
                ?.Value;
            downloadUrl = enclosure?.Attribute("url")?.Value;
            return TryExtractVersion(versionValue, out version);
        }

        private static string? ReplaceAppVersion(string? value, string? currentVersion, string latestVersion)
        {
            return string.IsNullOrEmpty(value) || string.IsNullOrEmpty(currentVersion)
                ? value
                : value.Replace(currentVersion, latestVersion, StringComparison.OrdinalIgnoreCase);
        }

        internal static void ApplyAppVersion(NbuildApp app, string? latestVersion)
        {
            if (string.IsNullOrEmpty(latestVersion) || string.IsNullOrEmpty(app.Version))
            {
                return;
            }

            var currentVersion = app.Version;
            if (!string.Equals(currentVersion, latestVersion, StringComparison.OrdinalIgnoreCase))
            {
                app.StoredHash = null;
            }
            app.InstallPath = ReplaceAppVersion(app.InstallPath, currentVersion, latestVersion);
            app.AppFileName = ReplaceAppVersion(app.AppFileName, currentVersion, latestVersion);
            app.WebDownloadFile = ReplaceAppVersion(app.WebDownloadFile, currentVersion, latestVersion);
            app.DownloadedFile = ReplaceAppVersion(app.DownloadedFile, currentVersion, latestVersion);
            app.InstallCommand = ReplaceAppVersion(app.InstallCommand, currentVersion, latestVersion);
            app.InstallArgs = ReplaceAppVersion(app.InstallArgs, currentVersion, latestVersion);
            app.UninstallCommand = ReplaceAppVersion(app.UninstallCommand, currentVersion, latestVersion);
            app.UninstallArgs = ReplaceAppVersion(app.UninstallArgs, currentVersion, latestVersion);
            app.Version = latestVersion;
        }

        public static IEnumerable<NbuildApp> GetApps(string? json)
        {
            if (string.IsNullOrEmpty(json))
            {
                throw new ArgumentNullException(nameof(json));
            }

            // Strip quotes if they are present around the json parameter
            if (json.StartsWith('"') && json.EndsWith('"') && json.Length > 1)
            {
                json = json.Substring(1, json.Length - 2);
            }

            // check if json is a file path
            if (File.Exists(json))
            {
                json = File.ReadAllText(json);

                if (string.IsNullOrEmpty(json))
                {
                    throw new ArgumentNullException(nameof(json));
                }
            }
            else if (Path.IsPathRooted(json) ||
                     json.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                     json.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) ||
                     json.EndsWith(".yml", StringComparison.OrdinalIgnoreCase))
            {
                throw new FileNotFoundException(
                    $"Tool manifest not found at '{json}'. " +
                    "Provide an existing manifest with --manifest <path> (or --json <path>).");
            }

            var listAppData = DeserializeManifest(json);

            // make sure version matches supported version
            if (listAppData.Version != SupportedVersion)
            {
                throw new ArgumentException($"Manifest version {listAppData.Version} is not supported. Please use version {SupportedVersion}");
            }

            ConfigureDownloadsDirectory(listAppData.DownloadPath);

            foreach (var appData in listAppData.NbuildAppList)
            {
                Validate(appData);
                UpdateEnvironmentVariables(appData);
                yield return appData;
            }
        }

        private static NbuildApps DeserializeManifest(string content)
        {
            var isYaml = content.TrimStart().StartsWith("Version:", StringComparison.OrdinalIgnoreCase) ||
                content.TrimStart().StartsWith("version:", StringComparison.OrdinalIgnoreCase);
            try
            {
                if (isYaml)
                {
                    return new DeserializerBuilder()
                        .WithNamingConvention(NullNamingConvention.Instance)
                        .IgnoreUnmatchedProperties()
                        .Build()
                        .Deserialize<NbuildApps>(content)
                        ?? throw new ArgumentException("Failed to parse YAML manifest to a tool list.");
                }

                return JsonSerializer.Deserialize<NbuildApps>(content)
                    ?? throw new ArgumentException("Failed to parse JSON manifest to a tool list.");
            }
            catch (YamlDotNet.Core.YamlException ex)
            {
                var location = ex.Start.Line > 0
                    ? $" at line {ex.Start.Line}, column {ex.Start.Column}"
                    : string.Empty;
                throw new ArgumentException(
                    $"Invalid YAML format{location}: {GetDetailedExceptionMessage(ex)}",
                    ex);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"Invalid JSON format: {ex.Message}. Please check the manifest for proper escaping.", ex);
            }
        }

        private static string GetDetailedExceptionMessage(Exception exception)
        {
            var messages = new List<string>();
            for (var current = exception; current != null; current = current.InnerException)
            {
                if (!string.IsNullOrWhiteSpace(current.Message) &&
                    !messages.Contains(current.Message, StringComparer.Ordinal))
                {
                    messages.Add(current.Message);
                }
            }

            return string.Join(" -> ", messages);
        }

        private static void ConfigureDownloadsDirectory(string? downloadPath)
        {
            if (!string.IsNullOrWhiteSpace(downloadPath))
            {
                DownloadsDirectory = Environment.ExpandEnvironmentVariables(downloadPath);
            }

            Directory.CreateDirectory(DownloadsDirectory);
        }

        /// <summary>
        /// Searches for an application by name in the current working directory and returns matching apps.
        /// </summary>
        /// <param name="name">The name of the application to search for.</param>
        /// <param name="version">Optional version override. If specified, overrides the version in the JSON file.</param>
        /// <param name="availableApps">Output parameter that returns a list of available apps found during the search (name and version).</param>
        /// <returns>A list of matching NbuildApp objects. If multiple apps share the same name and no version is specified, an exception is thrown.</returns>
        public static List<NbuildApp> GetAppsFromCurrentDirectory(string name, string? version, out List<string> availableApps, string? json = null)
        {
            var availableAppsSet = new HashSet<string>();
            var result = new List<NbuildApp>();

            if (string.IsNullOrEmpty(name))
            {
                throw new ArgumentNullException(nameof(name));
            }

            NbuildApp? foundApp = null;

            // Named installs search an explicitly supplied manifest before the standard YAML fallback locations.
            var searchFilePaths = !string.IsNullOrWhiteSpace(json)
                ? new[] { json }
                : new[]
                {
                    Path.Combine(Directory.GetCurrentDirectory(), "apps.yaml"),
                    Path.Combine(AppContext.BaseDirectory, "apps.yaml"),
                    DefaultAppsFile
                };

            var appsFileFound = false;

            foreach (var appsFilePath in searchFilePaths)
            {
                if (!File.Exists(appsFilePath))
                {
                    if (Verbose)
                    {
                        ConsoleHelper.WriteVerbose($"apps.yaml file does not exist: {appsFilePath}");
                    }
                    continue;
                }

                appsFileFound = true;
                
                if (Verbose)
                {
                    ConsoleHelper.WriteVerbose($"Found apps.yaml: {appsFilePath}");
                }

                try
                {
                    var manifestContent = File.ReadAllText(appsFilePath);
                    var listAppData = DeserializeManifest(manifestContent);

                    if (listAppData == null || listAppData.NbuildAppList == null)
                    {
                        continue;
                    }

                    // Make sure version matches supported version
                    if (listAppData.Version != SupportedVersion)
                    {
                        // Log warning but continue searching other files
                        ConsoleHelper.WriteWarning($"Warning: Skipping {Path.GetFileName(appsFilePath)} - unsupported version {listAppData.Version}. Supported version: {SupportedVersion}");
                        continue;
                    }

                    foreach (var appData in listAppData.NbuildAppList)
                    {
                        availableAppsSet.Add($"{appData.Name} - Version: {appData.Version}");

                        // Match by name only - version parameter is for override, not filtering
                        if (string.Equals(appData.Name, name, StringComparison.OrdinalIgnoreCase))
                        {
                            // No version specified: if multiple configs share the same name, fail explicitly
                            if (string.IsNullOrEmpty(version))
                            {
                                if (foundApp == null)
                                {
                                    foundApp = appData;
                                }
                                else
                                {
                                    throw new ArgumentException(
                                        $"Multiple apps found with name '{name}'. Please specify a version. " +
                                        $"Examples: '{name}' version '{foundApp.Version}', '{name}' version '{appData.Version}'.");
                                }
                            }
                            else
                            {
                                // Version specified: allow multiple, take the first one (will be overridden anyway)
                                if (foundApp == null)
                                {
                                    foundApp = appData;
                                }
                            }
                        }
                    }

                    // If we found a match in a higher-priority file (current directory) and no version specified, stop searching
                    if (foundApp != null && string.IsNullOrEmpty(version))
                    {
                        break; // Use the first match found (current directory takes precedence)
                    }
                }
                catch (Exception ex) when (ex is not ArgumentException)
                {
                    // Log warning but continue searching other files
                    ConsoleHelper.WriteWarning($"Warning: Failed to parse {Path.GetFileName(appsFilePath)}: {ex.Message}");
                }
            }

            if (!appsFileFound)
            {
                throw new FileNotFoundException($"No apps.json file found in search paths: {string.Join(", ", searchFilePaths)}");
            }

            if (foundApp != null)
            {
                if (Verbose)
                {
                    ConsoleHelper.WriteVerbose($"Matched app: {foundApp.Name} (Version: {foundApp.Version})");
                }
                
                // Apply version override if specified BEFORE processing templates
                if (!string.IsNullOrEmpty(version))
                {
                    if (Verbose)
                    {
                        ConsoleHelper.WriteVerbose($"Overriding version: {foundApp.Version} -> {version}");
                    }
                    if (!string.Equals(foundApp.Version, version, StringComparison.OrdinalIgnoreCase))
                    {
                        foundApp.StoredHash = null;
                    }
                    foundApp.Version = version;
                }

                // Now validate and update environment variables with the correct version
                Validate(foundApp);
                UpdateEnvironmentVariables(foundApp);

                result.Add(foundApp);
            }

            // Convert HashSet to List for out parameter (ensures no duplicates)
            availableApps = availableAppsSet.ToList();

            return result;
        }

        private static void Validate(NbuildApp nbuildApp)
        {
            if (string.IsNullOrEmpty(nbuildApp.Name))
            {
                throw new ArgumentException("Name is required");
            }
            if (string.IsNullOrEmpty(nbuildApp.WebDownloadFile))
            {
                throw new ArgumentException("WebDownloadFile is required");
            }
            if (string.IsNullOrEmpty(nbuildApp.DownloadedFile))
            {
                throw new ArgumentException("DownloadedFile is required");
            }
            if (string.IsNullOrEmpty(nbuildApp.InstallCommand))
            {
                throw new ArgumentException("InstallCommand is required");
            }
            if (string.IsNullOrEmpty(nbuildApp.InstallArgs))
            {
                throw new ArgumentException("InstallArgs is required");
            }
            if (string.IsNullOrEmpty(nbuildApp.Version))
            {
                throw new ArgumentException("Version is required");
            }
            if (string.IsNullOrEmpty(nbuildApp.InstallPath))
            {
                throw new ArgumentException("InstallPath is required");
            }

            // Perform validation
            var validationResults = new List<ValidationResult>();
            var validationContext = new ValidationContext(nbuildApp);
            bool isValid = Validator.TryValidateObject(nbuildApp, validationContext, validationResults, true);

            if (!isValid)
            {
                var sb = new StringBuilder();
                foreach (var validationResult in validationResults)
                {
                    sb.Append($"{validationResult.ErrorMessage} ");
                }
                throw new ArgumentException(sb.ToString());
            }
            ValidJson = true;

        }

        /// <summary>  
        /// Updates the properties of the given NbuildApp instance by replacing placeholder variables  
        /// (e.g., $(Version), $(ProgramFiles), $(AppFileName), etc.) with their actual values.  
        /// This prepares the app configuration for use in the build process.  
        /// </summary> 
        private static void UpdateEnvironmentVariables(NbuildApp nbuildApp)
        {
            if (!ValidJson) throw new InvalidOperationException("Json is not valid");

            string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            // Update variables with $(...)
            nbuildApp.InstallPath = nbuildApp.InstallPath!
                .Replace("$(Version)", nbuildApp.Version)
                .Replace("$(ProgramFiles)", programFiles)
                .Replace("$(ProgramFilesX86)", programFilesX86);

            nbuildApp.AppFileName = nbuildApp.AppFileName!
                .Replace("$(InstallPath)", nbuildApp.InstallPath);

            nbuildApp.WebDownloadFile = nbuildApp.WebDownloadFile!
                .Replace("$(Name)", nbuildApp.Name)
                .Replace("$(Version)", nbuildApp.Version)
                .Replace("$(AppFileName)", nbuildApp.AppFileName);

            nbuildApp.DownloadedFile = nbuildApp.DownloadedFile!
                .Replace("$(Name)", nbuildApp.Name)
                .Replace("$(Version)", nbuildApp.Version)
                .Replace("$(AppFileName)", nbuildApp.AppFileName);

            nbuildApp.InstallCommand = nbuildApp.InstallCommand!
                .Replace("$(Version)", nbuildApp.Version)
                .Replace("$(DownloadedFile)", nbuildApp.DownloadedFile);

            nbuildApp.UninstallCommand = nbuildApp.UninstallCommand!
                .Replace("$(Version)", nbuildApp.Version)
                .Replace("$(DownloadedFile)", nbuildApp.DownloadedFile)
                .Replace("$(InstallPath)", nbuildApp.InstallPath)
                .Replace("$(ProgramFiles)", programFiles)
                .Replace("$(ProgramFilesX86)", programFilesX86);

            nbuildApp.InstallArgs = nbuildApp
                .InstallArgs!.Replace("$(Version)", nbuildApp.Version)
                .Replace("$(InstallPath)", nbuildApp.InstallPath)
                .Replace("$(AppFileName)", nbuildApp.AppFileName)
                .Replace("$(DownloadedFile)", nbuildApp.DownloadedFile)
                .Replace("$(ProgramFiles)", programFiles)
                .Replace("$(ProgramFilesX86)", programFilesX86);

            nbuildApp.UninstallArgs = nbuildApp
                .UninstallArgs!.Replace("$(Version)", nbuildApp.Version)
                .Replace("$(InstallPath)", nbuildApp.InstallPath)
                .Replace("$(AppFileName)", nbuildApp.AppFileName)
                .Replace("$(DownloadedFile)", nbuildApp.DownloadedFile)
                .Replace("$(ProgramFiles)", programFiles)
                .Replace("$(ProgramFilesX86)", programFilesX86);


            if (!Path.IsPathRooted(nbuildApp.InstallPath)) throw new ArgumentException($"App: {nbuildApp.Name}, InstallPath {nbuildApp.InstallPath} must be rooted. i.e. C:\\Program Files\\Nbuild");
        }

        /// <summary>
        /// Displays git information if git is configured and folder is git repository.
        /// </summary>
        /// <param name="verbose">Whether to display verbose output.</param>
        /// <param name="dryRun">Whether to perform a dry run.</param>
        public static ResultHelper DisplayGitInfo(bool verbose = false, bool dryRun = false)
        {
            if (dryRun)
            {
                ConsoleHelper.WriteVerbose("DRY-RUN: Displaying git repository information (read-only operation).");
                return ResultHelper.Success();
            }

            var project = Path.GetFileName(Directory.GetCurrentDirectory());
            var gitWrapper = new GitWrapper();
            if (string.IsNullOrEmpty(gitWrapper.Branch))
            {
                ConsoleHelper.WriteError($"Error: [{project}] directory is not a git repository");
                return ResultHelper.Fail(-1, "Not a git repository");
            }
            ConsoleHelper.WriteVerbose($"Project [{project}] Branch [{gitWrapper.Branch}] Tag [{gitWrapper.Tag}]");
            return ResultHelper.Success();
        }

        /// <summary>
        /// Sets a tag in the current git repository.
        /// </summary>
        /// <param name="tag">The string representing the tag to set.</param>    
        /// <param name="verbose">Whether to display verbose output.</param>
        /// <param name="dryRun">Whether to perform a dry run without making actual changes.</param>
        public static ResultHelper SetTag(string? tag, bool verbose = false, bool dryRun = false, bool push = false, bool quiet = false)
        {
            var gitWrapper = new GitWrapper(verbose: verbose, quiet: quiet);
            if (string.IsNullOrEmpty(tag))
            {
                if (!quiet) ConsoleHelper.WriteError("Error: valid tag is required");
                return ResultHelper.Fail(-1, "Tag is required");
            }

            if (dryRun)
            {
                if (!quiet)
                {
                    ConsoleHelper.WriteVerbose($"DRY-RUN: Would create or replace local git tag: {tag}");
                    if (push)
                    {
                        ConsoleHelper.WriteVerbose($"DRY-RUN: Would push tag {tag} to origin");
                    }
                    ConsoleHelper.WriteVerbose("DRY-RUN: No actual changes will be made to the repository or remote.");
                }
                return ResultHelper.Success();
            }

            if (!gitWrapper.SetTag(tag))
            {
                return ResultHelper.Fail(-1, $"Failed to create local tag '{tag}'");
            }

            if (push && !gitWrapper.PushTag(tag))
            {
                return ResultHelper.Fail(-1, $"Tag '{tag}' was created locally but failed to push to origin");
            }

            if (quiet)
            {
                Console.WriteLine(tag);
            }
            else
            {
                DisplayGitInfo();
            }

            return ResultHelper.Success();
        }

        public static ResultHelper PushTag(string? tag, bool verbose = false, bool quiet = false)
        {
            if (string.IsNullOrWhiteSpace(tag))
            {
                if (!quiet) ConsoleHelper.WriteError("Error: valid tag is required");
                return ResultHelper.Fail(-1, "Tag is required");
            }

            var gitWrapper = new GitWrapper(verbose: verbose, quiet: quiet);
            if (!gitWrapper.PushTag(tag))
            {
                return ResultHelper.Fail(-1, $"Failed to push tag '{tag}' to origin");
            }

            if (quiet)
            {
                Console.WriteLine(tag);
            }
            else
            {
                ConsoleHelper.WriteSuccess($"Pushed tag '{tag}' to origin.");
            }

            return ResultHelper.Success();
        }

        public static ResultHelper GetTag(bool quiet = false)
        {
            var tag = new GitWrapper().GetTagQuietly();
            if (string.IsNullOrWhiteSpace(tag))
            {
                const string message = "No local Git tag was found, or the current directory is not a Git repository.";
                if (!quiet)
                {
                    ConsoleHelper.WriteError($"Error: {message}");
                }

                return ResultHelper.Fail(-1, message);
            }

            Console.WriteLine(tag);
            return ResultHelper.Success();
        }

        public static ResultHelper GetBranch(bool quiet = false)
        {
            var branch = new GitWrapper().GetBranchQuietly();
            if (string.IsNullOrWhiteSpace(branch))
            {
                const string message = "Not a Git repository or no current branch was found.";
                if (!quiet)
                {
                    ConsoleHelper.WriteError($"Error: {message}");
                }

                return ResultHelper.Fail(-1, message);
            }

            Console.WriteLine(branch);
            return ResultHelper.Success();
        }

        /// <summary>
        /// Sets the auto tag based on the provided build type and optionally pushes the tag.
        /// </summary>
        /// <param name="buildType">The build type (string): STAGE | PROD.</param>
        /// <param name="push">A boolean flag indicating whether to push the tag after setting it. Default is false.</param>
        /// <param name="verbose">Whether to display verbose output.</param>
        /// <param name="dryRun">Whether to perform a dry run without making actual changes.</param>
        public static ResultHelper SetAutoTag(string? buildType, bool push = false, bool verbose = false, bool dryRun = false, bool quiet = false)
        {
            if (string.IsNullOrEmpty(buildType))
            {
                if (!quiet) ConsoleHelper.WriteError("Error: valid build type is required");
                return ResultHelper.Fail(-1, "Build type is required");
            }

            if (!buildType.Equals(nameof(Enums.BuildType.STAGE), StringComparison.OrdinalIgnoreCase) &&
                !buildType.Equals(nameof(Enums.BuildType.PROD), StringComparison.OrdinalIgnoreCase))
            {
                if (!quiet) ConsoleHelper.WriteError("Error: valid build type is required (STAGE or PROD)");
                return ResultHelper.Fail(-1, "Invalid build type");
            }

            var gitWrapper = new GitWrapper(verbose: verbose, quiet: quiet);
            string? currentTag = gitWrapper.Tag;
            string? nextTag = gitWrapper.AutoTag(buildType);
            if (string.IsNullOrEmpty(nextTag))
            {
                return ResultHelper.Fail(-1, "AutoTag failed");
            }

            if (dryRun)
            {
                if (!quiet)
                {
                    ConsoleHelper.WriteVerbose($"DRY-RUN: Current git tag: {currentTag}");
                    ConsoleHelper.WriteVerbose($"DRY-RUN: Would compute and set a {buildType} git tag: {nextTag}.");
                    ConsoleHelper.WriteVerbose("DRY-RUN: Would create tag file: .temp\\.tag");
                    if (push)
                    {
                        ConsoleHelper.WriteVerbose($"DRY-RUN: Would push the computed tag {nextTag} to origin");
                    }
                    ConsoleHelper.WriteVerbose("DRY-RUN: No actual changes will be made to the repository or remote.");
                }
                else
                {
                    Console.WriteLine(nextTag);
                }

                return ResultHelper.Success();
            }

            if (!gitWrapper.SetTag(nextTag))
            {
                return ResultHelper.Fail(-1, $"Failed to create local tag '{nextTag}'");
            }

            var tempDirectory = Path.Combine(Environment.CurrentDirectory, ".temp");
            Directory.CreateDirectory(tempDirectory);
            File.WriteAllText(Path.Combine(tempDirectory, ".tag"), nextTag + Environment.NewLine);
            if (!quiet)
            {
                ConsoleHelper.WriteSuccess("Created tag file: .temp\\.tag");
            }

            if (push && !gitWrapper.PushTag(nextTag))
            {
                return ResultHelper.Fail(-1, $"Tag '{nextTag}' was created locally but failed to push to origin");
            }

            if (quiet)
            {
                Console.WriteLine(nextTag);
            }
            else
            {
                DisplayGitInfo();
            }

            return ResultHelper.Success();
        }

        /// <summary>
        /// Displays the current git branch in the local repository.
        /// </summary>
        public static ResultHelper DisplayGitBranch()
        {
            var gitWrapper = new GitWrapper();
            if (string.IsNullOrEmpty(gitWrapper.Branch))
            {
                ConsoleHelper.WriteError($"Error: Not a git repository");
                return ResultHelper.Fail(-1, "Not a git repository");
            }
            ConsoleHelper.WriteVerbose($"Current branch: {gitWrapper.Branch}");
            DisplayGitInfo();
            return ResultHelper.Success();
        }

        /// <summary>
        /// Clones a Git repository to the specified path.
        /// </summary>
        /// <param name="options">The CLI options containing the repository URL and target path.</param>
        /// <returns>
        /// A <see cref="ResultHelper"/> indicating the success or failure of the operation.
        /// </returns>
        /// <remarks>
        /// This method uses the <see cref="GitWrapper"/> class to clone a Git repository. 
        /// If the URL is not provided in the options, an error message is displayed, and the operation fails.
        /// Upon successful cloning, the working directory is switched to the cloned repository's directory.
        /// </remarks>
        public static ResultHelper Clone(string? url, string? path, bool verbose = false, bool dryRun = false)
        {
            if (dryRun)
            {
                var msg = $"DRY-RUN: would clone {url} to {path ?? Environment.CurrentDirectory}";
                ConsoleHelper.WriteVerbose(msg);
                return ResultHelper.Success(msg);
            }
            var gitWrapper = new GitWrapper(verbose: verbose);
            if (string.IsNullOrEmpty(url))
            {
                ConsoleHelper.WriteError($"Error: valid url is required");
                return ResultHelper.Fail(-1, "Valid url is required");
            }

            if (string.IsNullOrEmpty(path))
            {
                path = Environment.CurrentDirectory;
            }

            var result = gitWrapper.CloneProject(url, path);
            if (result.IsSuccess())
            {
                ConsoleHelper.WriteVerbose($"Project cloned successfully to {path.TrimEnd('\\')}\\{GitWrapper.ProjectNameFromUrl(url)}");
                return ResultHelper.Success();
            }
            else
            {
                ConsoleHelper.WriteError($"{result.GetFirstOutput()}");
                return ResultHelper.Fail(-1, "Clone failed");
            }
        }
        /// <summary>
        /// Deletes the specified tag.
        /// </summary>
        /// <param name="tag">The string representing the tag to delete.</param>
        /// <param name="verbose">Whether to display verbose output.</param>
        /// <param name="dryRun">Whether to perform a dry run without making actual changes.</param>
        public static ResultHelper DeleteTag(string? tag, bool verbose = false, bool dryRun = false, bool deleteRemote = false, bool quiet = false)
        {
            if (string.IsNullOrEmpty(tag))
            {
                if (!quiet) ConsoleHelper.WriteError("Error: valid tag is required");
                return ResultHelper.Fail(-1, "Tag is required");
            }

            if (dryRun)
            {
                if (!quiet)
                {
                    ConsoleHelper.WriteVerbose($"DRY-RUN: Would delete local tag '{tag}'");
                    if (deleteRemote)
                    {
                        ConsoleHelper.WriteVerbose($"DRY-RUN: Would also delete tag '{tag}' from origin");
                    }
                    ConsoleHelper.WriteVerbose("DRY-RUN: No actual changes will be made to the repository or remote.");
                }
                return ResultHelper.Success();
            }

            var gitWrapper = new GitWrapper(verbose: verbose, quiet: quiet);
            if (!gitWrapper.DeleteTag(tag, deleteRemote))
            {
                return ResultHelper.Fail(-1, $"Failed to delete tag '{tag}'");
            }

            if (!quiet)
            {
                DisplayGitInfo();
            }

            return ResultHelper.Success();
        }

        public static ResultHelper ListTags(bool all = false, bool verbose = false, bool quiet = false)
        {
            var gitWrapper = new GitWrapper(verbose: verbose, quiet: quiet);
            if (!gitWrapper.IsGitRepository())
            {
                ConsoleHelper.WriteError("Error: Not a git repository");
                return ResultHelper.Fail(-1, "Not a git repository");
            }

            if (!gitWrapper.TryListLocalTags(out var localTags))
            {
                return ResultHelper.Fail(-1, "Failed to list local tags");
            }

            var listedTags = all ? localTags : localTags.Take(10).ToList();
            if (listedTags.Count == 0)
            {
                Console.WriteLine("No local tags found.");
            }
            else
            {
                foreach (var tag in listedTags)
                {
                    Console.WriteLine(tag);
                }
            }

            if (!gitWrapper.TryListRemoteTags(out var remoteTags))
            {
                return ResultHelper.Fail(-1, "Failed to list remote tags");
            }

            var remoteTagSet = new HashSet<string>(remoteTags, StringComparer.Ordinal);
            var localTagSet = new HashSet<string>(localTags, StringComparer.Ordinal);
            var remoteTagsToCompare = all ? remoteTags : remoteTags.Take(10).ToList();
            var localOnlyTags = listedTags.Where(tag => !remoteTagSet.Contains(tag)).ToList();
            var remoteOnlyTags = remoteTagsToCompare.Where(tag => !localTagSet.Contains(tag)).ToList();
            if (localOnlyTags.Count > 0 || remoteOnlyTags.Count > 0)
            {
                Console.WriteLine();
                if (localOnlyTags.Count > 0)
                {
                    Console.WriteLine($"local: {string.Join(", ", localOnlyTags)}");
                }
                if (remoteOnlyTags.Count > 0)
                {
                    Console.WriteLine($"remote: {string.Join(", ", remoteOnlyTags)}");
                }
            }

            return ResultHelper.Success();
        }

        /// <summary>
        /// Creates a new release in the specified repository.
        /// </summary>
        /// <param name="repo">The repository name.</param>
        /// <param name="tag">The tag name for the release.</param>
        /// <param name="branch">The branch name for the release.</param>
        /// <param name="assetFileName">The path to the asset to be included in the release.</param>
        /// <returns>True if the release was created successfully, otherwise false.</returns>
        /// <remarks>
        /// This method creates a new release in the specified repository using the provided tag, branch, and asset path.
        /// It utilizes the ReleaseService to interact with the GitHub API.
        /// If the release creation is successful, it returns true; otherwise, it logs the error and returns false.
        /// </remarks>
        public static async Task<ResultHelper> CreateRelease(string repo, string tag, string branch, string assetFileName, bool preRelease = false, bool dryRun = false, bool verbose = false)
        {
            if (dryRun)
            {
                var msg = $"DRY-RUN: would create {(preRelease ? "pre-release" : "release")} for {repo} with tag {tag} and asset {assetFileName}";
                ConsoleHelper.WriteVerbose(msg);
                return ResultHelper.Success(msg);
            }
            var releaseService = new ReleaseService(repo);

            var release = new Release
            {
                TagName = tag,
                TargetCommitish = branch,  // This usually is the branch name
                Name = tag,
                Body = "Description of the release",  // should be pulled from GetLatestReleaseAsync
                Draft = false,
                Prerelease = preRelease,
            };

            // Create a release
            var responseMessage = await releaseService.CreateRelease(release, assetFileName, verbose);
            if (responseMessage.IsSuccessStatusCode)
            {
                return ResultHelper.Success();
            }
            else
            {
                // read content
                Console.WriteLine($"Failed to create release: {responseMessage.StatusCode}");
                var content = await responseMessage.Content.ReadAsStringAsync();
                Console.WriteLine(content);
                return ResultHelper.Fail(-1, $"Failed to create release: {responseMessage.StatusCode} - {content}");
            }
        }

        /// <summary>
        /// Deletes a GitHub release identified by its repository and tag.
        /// The Git tag itself is not deleted.
        /// </summary>
        public static async Task<ResultHelper> DeleteRelease(string repo, string tag, bool dryRun = false, bool verbose = false)
        {
            if (string.IsNullOrWhiteSpace(repo))
            {
                ConsoleHelper.WriteError("Error: valid GitHub repository in owner/name or URL format is required");
                return ResultHelper.Fail(-1, "Repository is required");
            }

            repo = repo.Trim();
            if (Uri.TryCreate(repo, UriKind.Absolute, out _))
            {
                if (!TryParseGitHubRepository(repo, out var parsedRepository) ||
                    string.IsNullOrWhiteSpace(parsedRepository))
                {
                    ConsoleHelper.WriteError($"Error: invalid GitHub repository URL '{repo}'");
                    return ResultHelper.Fail(-1, "Invalid GitHub repository URL");
                }

                repo = parsedRepository;
            }

            if (string.IsNullOrWhiteSpace(tag))
            {
                ConsoleHelper.WriteError("Error: valid release tag is required");
                return ResultHelper.Fail(-1, "Release tag is required");
            }

            if (dryRun)
            {
                var msg = $"DRY-RUN: would delete GitHub release for {repo} with tag {tag}; the Git tag would remain";
                ConsoleHelper.WriteVerbose(msg);
                return ResultHelper.Success(msg);
            }

            if (verbose)
            {
                ConsoleHelper.WriteVerbose($"Deleting GitHub release for repo: {repo}, tag: {tag}");
            }

            var factory = ReleaseServiceFactory ?? (r => new ReleaseServiceAdapter(r));
            var releaseService = factory(repo);
            var response = await releaseService.DeleteReleaseByTagAsync(tag);
            if (response.IsSuccessStatusCode)
            {
                return ResultHelper.Success();
            }

            var content = await response.Content.ReadAsStringAsync();
            var message = $"Failed to delete GitHub release for tag '{tag}' from {repo}. Status code: {response.StatusCode}. {content}";
            ConsoleHelper.WriteError(message);
            return ResultHelper.Fail(-1, message);
        }

        /// <summary>
        /// Downloads an asset from the specified release.
        /// </summary>
        /// <param name="repo">The repository name.</param>
        /// <param name="tag">The tag name for the release.</param>
        /// <param name="assetPath">The path where the asset will be downloaded.</param>
        /// <returns>True if the download was successful, otherwise false.</returns>
        /// <remarks>
        /// This method ensures that the assetPath includes a file name and that the download directory exists before attempting to download the asset.
        /// </remarks>/// 
        public static async Task<ResultHelper> DownloadAsset(string repo, string tag, string assetPath, bool dryRun = false)
        {
            if (dryRun)
            {
                var msg = $"DRY-RUN: would download asset for {repo} tag {tag} to path {assetPath}";
                ConsoleHelper.WriteVerbose(msg);
                return ResultHelper.Success(msg);
            }

            // Ensure the assetPath is a directory
            if (!Directory.Exists(assetPath))
            {
                throw new DirectoryNotFoundException($"The specified path is not a valid directory or does not exist: {assetPath}");
            }

            // Check if we have write access to the assetPath
            try
            {
                // remove '\' from end of path if present
                if (assetPath.EndsWith(Path.DirectorySeparatorChar.ToString()))
                {
                    assetPath = assetPath.TrimEnd(Path.DirectorySeparatorChar);
                }
                // Attempt to create a temporary file in the directory
                string tempFilePath = Path.Combine(assetPath, Path.GetRandomFileName());
                using FileStream fs = File.Create(tempFilePath, 1, FileOptions.DeleteOnClose);
            }
            catch (UnauthorizedAccessException)
            {
                throw new UnauthorizedAccessException($"No write access to the path: {assetPath}");
            }
            catch (Exception ex)
            {
                throw new Exception($"An error occurred while checking write access to the path: {assetPath}", ex);
            }

            var releaseService = new ReleaseService(repo);


            // download the asset
            var response = await releaseService.DownloadAssetByName(tag, $"{tag}.zip", assetPath);

            if (response.IsSuccessStatusCode)
            {
                return ResultHelper.Success();
            }
            else
            {
                Console.WriteLine($"Failed to download the asset. Status code: {response.StatusCode}");
                return ResultHelper.Fail(-1, $"Failed to download the asset. Status code: {response.StatusCode}");
            }
        }

        /// <summary>
        /// Uploads an asset to the specified release.
        /// </summary>
        /// <param name="repo">The repository name.</param>
        /// <param name="tag">The tag name for the release.</param>
        /// <param name="branch">The branch name for the release.</param>
        /// <param name="assetPath">The path to the asset to be uploaded.</param>
        public static async Task UploadAsset(string repo, string tag, string branch, string assetPath)
        {
            await Task.CompletedTask;
            throw new NotImplementedException();
        }

        public static async Task<ResultHelper> ListReleases(string repo, bool verbose = false, bool dryRun = false)
        {
            if (dryRun)
            {
                ConsoleHelper.WriteVerbose($"DRY-RUN: performing read-only fetch for repository: {repo}");
                ConsoleHelper.WriteVerbose($"DRY-RUN: no state-changing operations will be performed.");
            }

            var authService = new GitHubRelease.GitHubAuthService(verbose);
            var releaseService = new ReleaseService(repo, authService);
            var releases = await releaseService.ListReleasesAsync(verbose);

            if (releases == null || !releases.Any())
            {
                ConsoleHelper.WriteVerbose($"No releases found for repository: {repo}");
                return ResultHelper.Fail(-1, "No releases found");
            }

            ConsoleHelper.WriteVerbose($"Releases for repository: {repo}");
            foreach (var release in releases)
            {
                ConsoleHelper.WriteVerbose($"────────────────────────────────────────");

                ConsoleHelper.WriteWarning($"Tag: {release.TagName}");
                ConsoleHelper.WriteInfo($"Name: {release.Name}");
                ConsoleHelper.WriteInfo($"Pre-release: {(release.Prerelease ? "Yes" : "No")}");
                ConsoleHelper.WriteInfo($"Published: {release.PublishedAt}");
                if (verbose && !string.IsNullOrEmpty(release.Body))
                {
                    ConsoleHelper.WriteVerbose($"Description: {release.Body}");
                }

                if (verbose && release.Assets != null && release.Assets.Any())
                {
                    ConsoleHelper.WriteVerbose($"Assets:");
                    foreach (var asset in release.Assets)
                    {
                        ConsoleHelper.WriteVerbose($"  Name: {asset.Name}");
                        ConsoleHelper.WriteVerbose($"  Size: {asset.Size} bytes");
                        ConsoleHelper.WriteVerbose($"  Download URL: {asset.BrowserDownloadUrl}");
                    }
                }

                if (verbose && release.Author != null)
                {
                    ConsoleHelper.WriteVerbose($"Author: {release.Author}");
                }
            }
            ConsoleHelper.WriteVerbose($"────────────────────────────────────────");

            var successMessage = dryRun
                ? "DRY-RUN: successfully performed read-only fetch of releases"
                : "Successfully listed releases";

            return ResultHelper.Success(successMessage);
        }
    }
}
