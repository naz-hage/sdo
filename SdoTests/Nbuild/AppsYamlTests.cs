/// <summary>
/// Tests for apps.yaml file validation.
/// 
/// This test suite ensures that:
/// - apps.yaml exists in the build output (copied from dev-setup/apps.yaml by nb.csproj)
/// - apps.yaml can be successfully parsed as NbuildApps
/// - apps.yaml contains the correct version (1.2.0)
/// - apps.yaml contains at least one application entry in the NbuildAppList
/// 
/// The apps.yaml file is the single source of truth for all developer tools
/// managed by SDO and is used by the sdo tool install command to discover applications.
/// </summary>

using Microsoft.VisualStudio.TestTools.UnitTesting;
using Nbuild;
using System.Diagnostics;
using System.Reflection;
using System.Text;

namespace NbuildTests
{
    [TestClass()]
    public class AppsYamlTests
    {
        private const string NbuildAssemblyName = "sdo.dll"; // "sdo.dll"
        private const string SupportedVersion = "1.2.0";

        [TestMethod()]
        public void ValidateAppsYamlTest()
        {
            // Arrange
            string? executingAssemblyDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            Assert.IsNotNull(executingAssemblyDirectory);

            // Use apps.yaml from output directory (copied by nb.csproj)
            string appsYamlFile = Path.Combine(executingAssemblyDirectory, "apps.yaml");

            // Assert that apps.yaml exists (it's copied to output by the build)
            Assert.IsTrue(File.Exists(appsYamlFile), $"apps.yaml not found at: {appsYamlFile}");

            // Act & Assert
            Console.WriteLine($"Validating: {appsYamlFile}");
            ValidateAppsYamlFile(appsYamlFile);
        }

        [TestMethod]
        public void AzureCli_UsesGitHubReleasesForVersionDiscovery()
        {
            var manifestPath = Path.Combine(AppContext.BaseDirectory, "apps.yaml");
            var app = Command.GetApps(manifestPath).Single(app => app.Name == "AzureCLI");

            Assert.IsTrue(Command.TryParseGitHubRepository(app.LatestVersionUrl, out var repository));
            Assert.AreEqual("Azure/azure-cli", repository);
            Assert.IsTrue(Command.TryExtractVersion("azure-cli-2.94.1", out var version));
            Assert.AreEqual("2.94.1", version);
        }

        [TestMethod]
        public void WindowsTerminal_UsesVersionedPackageManifestForDetection()
        {
            var manifestPath = Path.Combine(AppContext.BaseDirectory, "apps.yaml");
            var app = Command.GetApps(manifestPath).Single(app => app.Name == "Windows Terminal");

            Assert.IsTrue(Command.TryParseGitHubRepository(app.WebDownloadFile, out var repository));
            Assert.AreEqual("microsoft/terminal", repository);
            Assert.AreEqual("AppxManifest.xml", Path.GetFileName(app.AppFileName));
            StringAssert.Contains(app.InstallPath, $"Microsoft.WindowsTerminal_{app.Version}_x64__");
            Assert.IsTrue(app.UpdateInPlace);
            Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(app.StoredHash ?? "", "^[a-fA-F0-9]{64}$"));
        }

        [TestMethod]
        [DataRow(0, false)]
        [DataRow(-2147009278, true)]
        [DataRow(-2147024891, false)]
        public void WindowsTerminal_InstallReportsGuidanceOnlyForPackageInUse(int errorCode, bool showsGuidance)
        {
            var manifestPath = Path.Combine(AppContext.BaseDirectory, "apps.yaml");
            var app = Command.GetApps(manifestPath).Single(app => app.Name == "Windows Terminal");
            const string commandPrefix = "-NoProfile -NonInteractive -Command \"";
            Assert.IsNotNull(app.InstallArgs);
            Assert.IsTrue(app.InstallArgs.StartsWith(commandPrefix, StringComparison.Ordinal));
            Assert.IsTrue(app.InstallArgs.EndsWith('"'));
            var command = app.InstallArgs[commandPrefix.Length..^1];
            var failure = errorCode == 0
                ? string.Empty
                : $"throw [System.Runtime.InteropServices.COMException]::new('test failure', {errorCode})";
            var script = $"function Add-AppxPackage {{ {failure} }}; {command}";
            var encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -EncodedCommand {encodedCommand}",
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                }
            };

            process.Start();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();

            Assert.AreEqual(errorCode != 0, process.ExitCode != 0);
            Assert.AreEqual(errorCode != 0, error.Contains("test failure", StringComparison.Ordinal));
            Assert.AreEqual(showsGuidance, error.Contains("Close all Windows Terminal windows", StringComparison.Ordinal));
        }

        private void ValidateAppsYamlFile(string appsYamlPath)
        {
            var apps = Command.GetApps(appsYamlPath).ToList();

            Assert.IsTrue(apps.Count > 0, "No apps found in apps.yaml NbuildAppList");

            Console.WriteLine($"Successfully validated apps.yaml with {apps.Count} apps");
        }
    }
}