using Nbuild;
using NbuildTasks;
using Ntools;
using System.Diagnostics;
using System.Reflection;

namespace NbuildTests
{
    [TestClass()]
    public class CommandTests
    {
        // Constants for test setup
        private const string NbuildAssemblyName = "sdo.dll";
        private const string NbuildAppListJsonFile = "ntools.json";
        private const string LocalTest = "LOCAL_TEST";
        private const string VersionToTest = "2.7.0";
        // Local test mode flag
        private bool? LocalTestMode;

        [TestMethod]
        public void TryParseGitHubRepository_AcceptsTaggedReleaseDownloadUrl()
        {
            var result = Command.TryParseGitHubRepository(
                "https://github.com/kubernetes/minikube/releases/download/v1.39.0/minikube-installer.exe",
                out var repository);

            Assert.IsTrue(result);
            Assert.AreEqual("kubernetes/minikube", repository);
        }

        [TestMethod]
        public void TryParseGitHubRepository_AcceptsLatestReleaseDownloadUrl()
        {
            var result = Command.TryParseGitHubRepository(
                "https://github.com/kubernetes/minikube/releases/latest/download/minikube-installer.exe",
                out var repository);

            Assert.IsTrue(result);
            Assert.AreEqual("kubernetes/minikube", repository);
        }

        [TestMethod]
        public void TryParseGitHubRepository_RejectsMalformedReleaseUrl()
        {
            var result = Command.TryParseGitHubRepository(
                "https://github.com/kubernetes/minikube/releases/latest/asset.exe",
                out var repository);

            Assert.IsFalse(result);
            Assert.IsNull(repository);
        }

        [TestMethod]
        public void TryExtractVersion_ExtractsVersionFromTagAndRejectsManifestPlaceholder()
        {
            Assert.IsTrue(Command.TryExtractVersion("v1.39.0", out var tagVersion));
            Assert.AreEqual("1.39.0", tagVersion);

            Assert.IsFalse(Command.TryExtractVersion("https://example.test/tool-v$(Version).zip", out var placeholderVersion));
            Assert.AreEqual(string.Empty, placeholderVersion);
        }

        [TestMethod]
        public void TryExtractMongoDbCurrentVersion_ExtractsCurrentRelease()
        {
            Assert.IsTrue(Command.TryExtractMongoDbCurrentVersion(
                "<option>9.0.4 (current)</option>",
                out var version));
            Assert.AreEqual("9.0.4", version);
        }

        [TestMethod]
        public void TryExtractLatestGoVersion_SelectsHighestStableRelease()
        {
            const string feed = """
                [
                  {"version":"go1.27rc1","stable":false},
                  {"version":"go1.27.2","stable":true},
                  {"version":"go1.27.10","stable":true},
                  {"version":"go1.28rc1","stable":true},
                  {"version":"go1.26.12","stable":true}
                ]
                """;

            Assert.IsTrue(Command.TryExtractLatestGoVersion(feed, out var version));
            Assert.AreEqual("1.27.10", version);
        }

        [TestMethod]
        [DataRow("""[{"version":"go1.28rc1","stable":false}]""")]
        [DataRow("""[{"version":null,"stable":true},{"version":"go1.28.0","stable":"true"}]""")]
        [DataRow("""{}""")]
        public void TryExtractLatestGoVersion_RejectsFeedsWithoutStableRelease(string feed)
        {
            Assert.IsFalse(Command.TryExtractLatestGoVersion(feed, out var version));
            Assert.AreEqual(string.Empty, version);
        }

        [TestMethod]
        public void TryExtractLatestNodeVersion_SelectsHighestStableWindowsRelease()
        {
            const string feed = """
                [
                  {"version":"v27.0.0-rc.1","files":["win-x64-zip"]},
                  {"version":"v26.2.0","files":["win-x64-zip"]},
                  {"version":"v26.10.0","files":["win-x64-zip"]},
                  {"version":"v28.0.0","files":["linux-x64"]},
                  {"version":"v25.9.0","files":["win-x64-zip"]}
                ]
                """;

            Assert.IsTrue(Command.TryExtractLatestNodeVersion(feed, out var version));
            Assert.AreEqual("26.10.0", version);
        }

        [TestMethod]
        [DataRow("""[{"version":"v27.0.0-rc.1","files":["win-x64-zip"]}]""")]
        [DataRow("""[{"version":"v26.0.0","files":["linux-x64"]}]""")]
        [DataRow("""[{"version":null,"files":["win-x64-zip"]},{"version":"v26.0.0","files":null}]""")]
        [DataRow("""{}""")]
        public void TryExtractLatestNodeVersion_RejectsFeedsWithoutStableWindowsRelease(string feed)
        {
            Assert.IsFalse(Command.TryExtractLatestNodeVersion(feed, out var version));
            Assert.AreEqual(string.Empty, version);
        }

        [TestMethod]
        public async Task UpdateManifest_GoNodeAndOtherDownload_UpdateIndependently()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(tempDir);
            var manifestPath = Path.Combine(tempDir, "apps.yaml");
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            File.WriteAllText(manifestPath, $$"""
                Version: "1.2.0"
                NbuildAppList:
                  - Name: "Go Lang"
                    Version: "1.25.3"
                    AppFileName: 'C:\tools\go.exe'
                    WebDownloadFile: "https://go.dev/dl/go$(Version).windows-amd64.msi"
                    LatestVersionUrl: "http://127.0.0.1:{{port}}/go"
                    LatestVersionStrategy: "go-downloads"
                    DownloadedFile: "go.msi"
                    InstallCommand: "msiexec.exe"
                    InstallArgs: "/i go.msi"
                    InstallPath: 'C:\tools'
                    UninstallCommand: "msiexec.exe"
                    UninstallArgs: "/x go.msi"
                    StoredHash: "old-go-hash"
                  - Name: "Node.js"
                    Version: "22.21.0"
                    AppFileName: 'C:\tools\node.exe'
                    WebDownloadFile: "https://nodejs.org/dist/v$(Version)/node-v$(Version)-win-x64.zip"
                    LatestVersionUrl: "http://127.0.0.1:{{port}}/node"
                    LatestVersionStrategy: "node-downloads"
                    DownloadedFile: "node.zip"
                    InstallCommand: "cmd.exe"
                    InstallArgs: "/c exit 0"
                    InstallPath: 'C:\tools'
                    UninstallCommand: "cmd.exe"
                    UninstallArgs: "/c exit 0"
                  - Name: "Other"
                    Version: "2.0.0"
                    AppFileName: 'C:\tools\other.exe'
                    WebDownloadFile: "http://127.0.0.1:{{port}}/other.zip"
                    DownloadedFile: "other.zip"
                    InstallCommand: "cmd.exe"
                    InstallArgs: "/c exit 0"
                    InstallPath: 'C:\tools'
                    UninstallCommand: "cmd.exe"
                    UninstallArgs: "/c exit 0"
                  - Name: "Unchanged"
                    Version: "2.1.0"
                    AppFileName: 'C:\tools\unchanged.exe'
                    WebDownloadFile: "http://127.0.0.1:{{port}}/unchanged.zip"
                    DownloadedFile: "unchanged.zip"
                    InstallCommand: "cmd.exe"
                    InstallArgs: "/c exit 0"
                    InstallPath: 'C:\tools'
                    UninstallCommand: "cmd.exe"
                    UninstallArgs: "/c exit 0"
                    StoredHash: "unchanged-hash"
                """);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var responseTask = Task.Run(async () =>
            {
                var requests = new List<string>();
                for (var i = 0; i < 4; i++)
                {
                    using var client = await listener.AcceptTcpClientAsync(timeout.Token);
                    using var stream = client.GetStream();
                    using var reader = new StreamReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
                    var request = await reader.ReadLineAsync(timeout.Token);
                    requests.Add(request ?? string.Empty);
                    string? line;
                    do
                    {
                        line = await reader.ReadLineAsync(timeout.Token);
                    }
                    while (!string.IsNullOrEmpty(line));

                    var body = request switch
                    {
                        "GET /go HTTP/1.1" => """[{"version":"go1.27.5","stable":true},{"version":"go1.28rc1","stable":false}]""",
                        "GET /node HTTP/1.1" => """[{"version":"v27.0.0-rc.1","files":["win-x64-zip"]},{"version":"v26.15.1","files":["win-x64-zip"]}]""",
                        _ => string.Empty
                    };
                    var headers = body.Length > 0
                        ? "Content-Type: application/json\r\n"
                        : "Content-Disposition: attachment; filename=\"other-2.1.0.zip\"\r\n";
                    var response = System.Text.Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\n{headers}Content-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
                    await stream.WriteAsync(response, timeout.Token);
                }

                return requests;
            });

            try
            {
                var result = Command.UpdateManifest(manifestPath);
                var requests = await responseTask;

                Assert.IsTrue(result.IsSuccess(), string.Join("; ", result.Output));
                CollectionAssert.Contains(requests, "GET /go HTTP/1.1");
                CollectionAssert.Contains(requests, "GET /node HTTP/1.1");
                CollectionAssert.Contains(requests, "HEAD /other.zip HTTP/1.1");
                var apps = Command.GetApps(manifestPath).ToList();
                var go = apps.Single(app => app.Name == "Go Lang");
                Assert.AreEqual("1.27.5", go.Version);
                Assert.AreEqual("https://go.dev/dl/go1.27.5.windows-amd64.msi", go.WebDownloadFile);
                Assert.IsNull(go.StoredHash);
                var node = apps.Single(app => app.Name == "Node.js");
                Assert.AreEqual("26.15.1", node.Version);
                Assert.AreEqual("https://nodejs.org/dist/v26.15.1/node-v26.15.1-win-x64.zip", node.WebDownloadFile);
                Assert.AreEqual("2.1.0", apps.Single(app => app.Name == "Other").Version);
                Assert.AreEqual("unchanged-hash", apps.Single(app => app.Name == "Unchanged").StoredHash);
            }
            finally
            {
                listener.Stop();
                File.Delete(manifestPath);
                Directory.Delete(tempDir);
            }
        }

        [TestMethod]
        public void TryExtractDockerAppcastVersion_ExtractsVersionAndDownloadUrl()
        {
            const string appcast = """
                <rss xmlns:sparkle="http://www.andymatuschak.org/xml-namespaces/sparkle">
                  <channel>
                    <item>
                      <enclosure url="https://desktop.docker.com/win/main/amd64/244584/Docker%20Desktop%20Installer.exe"
                                 sparkle:shortVersionString="4.97.0" />
                    </item>
                  </channel>
                </rss>
                """;

            Assert.IsTrue(Command.TryExtractDockerAppcastVersion(
                appcast,
                out var version,
                out var downloadUrl));
            Assert.AreEqual("4.97.0", version);
            Assert.AreEqual(
                "https://desktop.docker.com/win/main/amd64/244584/Docker%20Desktop%20Installer.exe",
                downloadUrl);
        }

        [TestMethod]
        public async Task CreateRelease_DryRun_PrintsDryRunMessage()
        {
            var result = await Command.CreateRelease("repo", "v1.0.0", "main", "asset.zip", false, true);
            Assert.IsTrue(result.IsSuccess());
            Assert.IsTrue(result.Output.Any(x => x.Contains("DRY-RUN")));
        }

        [TestMethod]
        public async Task DownloadAsset_DryRun_PrintsDryRunMessage()
        {
            var result = await Command.DownloadAsset("repo", "v1.0.0", "C:\\Temp", true);
            Assert.IsTrue(result.IsSuccess());
            Assert.IsTrue(result.Output.Any(x => x.Contains("DRY-RUN")));
        }

        [TestMethod]
        public void Install_DryRun_PrintsDryRunMessage()
        {
            var result = Command.Install("{\"NbuildAppList\":[]}", null, null, false, true);
            Assert.IsTrue(result.IsSuccess());
            Assert.IsTrue(result.Output.Any(x => x.Contains("DRY-RUN")));
        }

        [TestMethod]
        public void Install_DryRun_WithName_PrintsDryRunMessage()
        {
            var result = Command.Install(null, "NonExistentApp", null, false, true);
            Assert.IsTrue(result.IsSuccess());
            Assert.IsTrue(result.Output.Any(x => x.Contains("DRY-RUN")));
        }

        [TestMethod]
        public void Install_DryRun_WithNameAndVersion_PrintsDryRunMessage()
        {
            var result = Command.Install(null, "NonExistentApp", "1.0.0", false, true);
            Assert.IsTrue(result.IsSuccess());
            Assert.IsTrue(result.Output.Any(x => x.Contains("DRY-RUN")));
        }

        [TestMethod]
        public void Install_WithoutJsonOrName_Fails()
        {
            var result = Command.Install(null, null, null, false, false);
            Assert.IsFalse(result.IsSuccess());
            Assert.IsTrue(result.Output.Any(x => x.Contains("Either json file path or app name must be provided")));
        }

        [TestMethod]
        public void Uninstall_DryRun_PrintsDryRunMessage()
        {
            var result = Command.Uninstall("{\"NbuildAppList\":[]}", false, true);
            Assert.IsTrue(result.IsSuccess());
            Assert.IsTrue(result.Output.Any(x => x.Contains("DRY-RUN")));
        }

        [TestMethod]
        public void Uninstall_DryRun_WithNameTargetsOnlySelectedApp()
        {
            var result = Command.Uninstall("apps.yaml", false, true, "Crossplane CLI");

            Assert.IsTrue(result.IsSuccess());
            Assert.IsTrue(result.Output.Any(x => x.Contains("app 'Crossplane CLI'")));
            Assert.IsFalse(result.Output.Any(x => x.Contains("all apps")));
        }

        [TestMethod]
        public async Task ListReleases_DryRun_PrintsDryRunMessageAndFetchesData()
        {
            // Use a real repository for testing since dry-run now performs read-only fetches
            var result = await Command.ListReleases("naz-hage/sdo", false, true);
            Assert.IsTrue(result.IsSuccess(), "Expected ListReleases to succeed in dry-run mode.");
            Assert.IsTrue(result.Output.Any(x => x.Contains("DRY-RUN")), "Expected DRY-RUN message in output.");

            // In dry-run mode, list_release should still perform read-only network fetch per PBI-038 specs
            // This is acceptable behavior as documented: "reads allowed"
        }

        [TestMethod]
        public void Clone_DryRun_PrintsDryRunMessage()
        {
            var result = Command.Clone("https://github.com/naz-hage/getting-started", "c:\\temp", false, true);
            Assert.IsTrue(result.IsSuccess());
            Assert.IsTrue(result.Output.Any(x => x.Contains("DRY-RUN")));
        }

        [TestMethod]
        public void DownloadManifestFile_DryRun_ShouldNotPerformDownload()
        {
            // Reproduce the user's reported command:
            // .\nb\bin\Release\nb.exe download --json ".\dev-setup\ntools.json" --dry-run
            var manifestPath = @"C:\source\ntools\dev-setup\ntools.json";
            var result = Command.Download(manifestPath, false, true);

            // Dry-run should be reported as successful and include a DRY-RUN marker
            Assert.IsTrue(result.IsSuccess(), "Expected Download to succeed in dry-run mode.");
            Assert.IsTrue(result.Output.Any(x => x.Contains("DRY-RUN")), "Expected DRY-RUN message in output.");

            // It should NOT report actual downloads (e.g., 'apps to download' table header)
            Assert.IsFalse(result.Output.Any(x => x.Contains("apps to download") || x.Contains("Downloaded file") || x.Contains("| App name")), "Dry-run should not list actual downloads or table output.");
        }

        [TestMethod]
        public void DownloadTableRow_AlignsLongApplicationNames_WithoutStatusPrefix()
        {
            var shortRow = Command.FormatDownloadTableRow("7-zip", "7zip.exe", "00:00:03.49", 22, 30, 16);
            var longRow = Command.FormatDownloadTableRow("Dotnet Desktop Runtime", "dotnet_installer.exe", "00:00:12.55", 22, 30, 16);

            Assert.AreEqual(shortRow.Length, longRow.Length);
            Assert.AreEqual(shortRow.IndexOf("│", 1), longRow.IndexOf("│", 1));
            Assert.AreEqual(shortRow.LastIndexOf("│"), longRow.LastIndexOf("│"));
            Assert.IsFalse(longRow.StartsWith("√", StringComparison.Ordinal));
        }

        // Method to teardown test mode flag
        private void TeardownTestModeFlag()
        {
            // If local test mode is set, unset it
            if (LocalTestMode.HasValue)
            {
                // tear test mode
                var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = "REG.exe",
                        Arguments = $"delete HKCU\\Environment /F /V {LocalTest}",
                        WorkingDirectory = $"{Environment.GetFolderPath(Environment.SpecialFolder.System)}",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    }
                };

                var result = process.LockStart(true);
                Assert.IsTrue(result.IsSuccess());
            }
        }

        // Method to setup test mode flag
        private void SetupTestModeFlag()
        {
            var githubActions = Environment.GetEnvironmentVariable(LocalTest, EnvironmentVariableTarget.User);
            if (string.IsNullOrEmpty(githubActions))
            {
                // on local machine, Set GitHubActions to true
                LocalTestMode = true;

                // setup test mode
                var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = "setx.exe",
                        Arguments = $"{LocalTest} true",
                        WorkingDirectory = $"{Environment.GetFolderPath(Environment.SpecialFolder.System)}",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        CreateNoWindow = true
                    }
                };

                Assert.IsTrue(process.LockStart(true).IsSuccess());
            }
            LocalTestMode = true;
        }

        private string TestPath => "C:\\Temp\\nbuild2";
        // Test method for download functionality
        [TestMethod()]
        public void DownloadTest()
        {
            // Arrange
            SetupTestModeFlag();
            // JSON string for test setup
            var json = @"{
                ""Version"": ""1.2.0"",
                ""NbuildAppList"": [
                {
                ""Name"": ""nbuild"",
                ""Version"": ""VersionToTest"",
                ""AppFileName"": ""sdo.exe"",
                ""WebDownloadFile"": ""https://github.com/naz-hage/sdo/releases/download/$(Version)/sdo-$(Version).zip"",
                ""DownloadedFile"": ""sdo-$(Version).zip"",
                ""InstallCommand"": ""pwsh.exe"",
                ""InstallArgs"": ""-Command Expand-Archive -Path sdo-$(Version).zip -DestinationPath $(InstallPath) -Force"",
                ""InstallPath"": ""C:\\Temp\\nbuild2"",
                ""UninstallCommand"": ""pwsh.exe"",
                ""UninstallArgs"": ""-Command Remove-Item -Path '$(InstallPath)' -Recurse -Force""
                }
            ]
            }";
            json = json.Replace("VersionToTest", VersionToTest);

            // Act
            var result = Command.Download(json);

            // Assert
            Assert.IsTrue(result.IsSuccess());

            //teardown
            TeardownTestModeFlag();

            // Clean up downloaded files
            if (File.Exists(Path.Combine(TestPath, $"sdo-{VersionToTest}.zip")))
            {
                File.Delete(Path.Combine(TestPath, $"sdo-{VersionToTest}.zip"));
            }
        }

        [TestMethod()]
        public void DownloadUriNotFoundTest()
        {
            // Arrange
            SetupTestModeFlag();
            // JSON string for test setup
            var json = @"{
                ""Version"": ""1.2.0"",
                ""NbuildAppList"": [
                {
                ""Name"": ""nbuild"",
                ""Version"": ""0.0.0"",
                ""AppFileName"": ""nb.exe"",
                ""WebDownloadFile"": ""https://github.com/naz-hage/sdo/releases/download/$(Version)/sdo-$(Version).zip"",
                ""DownloadedFile"": ""sdo-$(Version).zip"",
                ""InstallCommand"": ""pwsh.exe"",
                ""InstallArgs"": ""-Command Expand-Archive -Path sdo-$(Version).zip -DestinationPath $(InstallPath) -Force"",
                ""InstallPath"": ""C:\\Temp\\nbuild2"",
                ""UninstallCommand"": ""pwsh.exe"",
                ""UninstallArgs"": ""-Command Remove-Item -Path '$(InstallPath)' -Recurse -Force""
                }
            ]
            }";

            try
            {
                // Act
                var result = Command.Download(json, true);
            }
            catch (Exception ex)
            {
                // Assert
                Assert.IsTrue(ex.Message.Contains("(404)"));

                Assert.IsTrue(ex.Message.Contains("Not Found"));
            }

            //teardown
            TeardownTestModeFlag();
        }

        // Test method for install from JSON file functionality
        [TestMethod()]
        [Ignore("Removed - ntools.json is no longer embedded as a resource. Use dev-setup/apps.yaml instead.")]
        public void InstallFromJsonFileTest()
        {
            SetupTestModeFlag();
            // Arrange read json from file from embedded resource

            string? executingAssemblyDirectory = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            Assert.IsNotNull(executingAssemblyDirectory);

            string json = Path.Combine(executingAssemblyDirectory, NbuildAppListJsonFile);
            var assembly = Path.Combine(executingAssemblyDirectory, NbuildAssemblyName);

            // Obtain the Assembly object representing the currently Nb.dll assembly
            Assembly nbAssembly = Assembly.LoadFrom(assembly);

            // Call GetManifestResourceNames on the executingAssembly object
            string[] resources = nbAssembly.GetManifestResourceNames();
            Console.WriteLine($"Resources in the assembly: {assembly}");

            foreach (string resource in resources)
            {
                Console.WriteLine(resource);
            }

            ResourceHelper.ExtractEmbeddedResourceFromAssembly(assembly, "nb.ntools.json", json);

            // Replace C:\\Program Files\\Nbuild with C:\\Temp\\nbuild2
            string jsonContent = File.ReadAllText(json);
            jsonContent = jsonContent.Replace("$(ProgramFiles)\\\\Nbuild", "C:\\\\Temp");

            // print json content to console as indented json

            Console.WriteLine(jsonContent);


            // Act
            var result = Command.Install(jsonContent, null, null, true);

            if (!result.IsSuccess() && result.Output.Count > 0)
            {

                Console.WriteLine(result.GetFirstOutput().Trim(' '));
            }

            var result2 = result.IsSuccess();

            // Assert
            Assert.IsTrue(result2);

            // teardown
            TeardownTestModeFlag();
        }

        // Test method for install functionality
        [TestMethod()]
        public void InstallTest()
        {
            SetupTestModeFlag();

            var json = @"{
                ""Version"": ""1.2.0"",
                ""NbuildAppList"": [
                    {
                        ""Name"": ""nbuild"",
                        ""Version"": ""versionToTest"",
                        ""AppFileName"": ""$(InstallPath)\\sdo.exe"",
                        ""WebDownloadFile"": ""https://github.com/naz-hage/sdo/releases/download/$(Version)/sdo-$(Version).zip"",
                        ""DownloadedFile"": ""sdo-$(Version).zip"",
                        ""InstallCommand"": ""pwsh.exe"",
                        ""InstallArgs"": ""-Command Expand-Archive -Path sdo-$(Version).zip -DestinationPath $(InstallPath) -Force"",
                        ""InstallPath"": ""C:\\Temp\\nbuild2"",
                        ""UninstallCommand"": ""pwsh.exe"",
                        ""UninstallArgs"": ""-Command Remove-Item -Path '$(InstallPath)' -Recurse -Force""
                    }
                ]
            }";
            // replace versionToTest with the actual version
            json = json.Replace("versionToTest", VersionToTest);

            // Act
            var result = Command.Install(json, null, null, verbose: true, dryRun: false);

            if (!result.IsSuccess() && result.Output.Count > 0)
            {

                Console.WriteLine(result.GetFirstOutput().Trim(' '));
            }

            var result2 = result.IsSuccess();

            // Assert
            Assert.IsTrue(result2);

            // teardown
            TeardownTestModeFlag();

            // Clean up downloaded files
            var downloadedFile = Path.Combine(TestPath, $"sdo-{VersionToTest}.zip");
            if (File.Exists(downloadedFile))
            {
                File.Delete(downloadedFile);
            }
        }

        // Test method for uninstall functionality
        [TestMethod()]
        public void UninstallTest()
        {
            // Arrange "C:\Program Files\7-Zip\7z.exe" x C:\Artifacts\ntools\Release\%1.zip -o"C:\Program Files\Nbuild" -y
            // var json = @"{
            //     ""Name"": ""nbuild"",
            //     ""Version"": ""1.2.0"",
            //     ""Url"": ""https://github.com/naz-hage/sdo/releases/download/$(Version)/sdo-$(Version).zip"",
            //     ""InstallFile"": ""sdo-$(Version).zip"",
            //     ""InstallCommand"": ""c:\\program files\\7-Zip\\7z.exe"",
            //     ""InstallArgs"": ""x sdo-$(Version).zip -o\""C:\\Temp\\nbuild2\"" -y""
            // }";
            // Use this json to test the install command in GitHub Actions because it doesn't have 7-Zip installed
            SetupTestModeFlag();

            var json = @"{
                ""Version"": ""1.2.0"",
                ""NbuildAppList"": [
                    {
                        ""Name"": ""nbuild"",
                        ""Version"": ""versionToTest"",
                        ""AppFileName"": ""$(InstallPath)\\sdo.exe"",
                        ""WebDownloadFile"": ""https://github.com/naz-hage/sdo/releases/download/$(Version)/sdo-$(Version).zip"",
                        ""DownloadedFile"": ""sdo-$(Version).zip"",
                        ""InstallCommand"": ""pwsh.exe"",
                        ""InstallArgs"": ""-Command Expand-Archive -Path sdo-$(Version).zip -DestinationPath $(InstallPath) -Force"",
                        ""InstallPath"": ""C:\\Temp\\nbuild2"",
                        ""UninstallCommand"": ""pwsh.exe"",
                        ""UninstallArgs"": ""-Command Remove-Item -Path '$(InstallPath)' -Recurse -Force""
                    }
                ]
            }";

            // replace versionToTest with the actual version
            json = json.Replace("versionToTest", VersionToTest);

            // Install the app first before uninstalling
            var result = Command.Install(json, null, null);
            Assert.IsTrue(result.IsSuccess());


            // Act
            result = Command.Uninstall(json, true);

            if (!result.IsSuccess() && result.Output.Count > 0)
            {

                Console.WriteLine(result.GetFirstOutput().Trim(' '));
            }

            var result2 = result.IsSuccess();

            // Assert
            Assert.IsTrue(result2);

            // teardown
            TeardownTestModeFlag();
        }


        // Test method for install exception when name is not defined
        [TestMethod()]
        public void InstallExceptionNameTest()
        {
            // Skip test if not running in admin mode
            if (!CurrentProcess.IsElevated())
            {
                Assert.Inconclusive("Test skipped because it requires admin privileges.");
            }

            // Arrange with json and no name define ""Name"": ""nbuild"",
            var json = @"{
                ""Version"": ""1.2.0"",
                ""NbuildAppList"": [
                    {
                    ""Version"": ""1.2.0"",
                    ""AppFileName"": ""sdo.exe"",
                    ""WebDownloadFile"": ""https://github.com/naz-hage/sdo/releases/download/$(Version)/sdo-$(Version).zip"",
                    ""DownloadedFile"": ""sdo-$(Version).zip"",
                    ""InstallCommand"": ""pwsh.exe"",
                    ""InstallArgs"": ""-Command Expand-Archive -Path sdo-$(Version).zip -DestinationPath $(InstallPath) -Force"",
                    ""InstallPath"": ""C:\\Temp\\nbuild2""
                    }
                ]
            }";

            ResultHelper result;
            // Act
            try
            {
                result = Command.Install(json, null, null);
            }
            catch (Exception ex)
            {
                result = ResultHelper.Fail(-1, $"Invalid json input: {ex.Message}");
            }

            // Assert an failed json parsing is returned 

            Assert.AreEqual("Invalid json input: Name is required", result.GetFirstOutput().Trim(' '));
        }

        // Test method for install exception when AppFileName is not defined
        [TestMethod()]
        public void InstallExceptionAppFileNameTest()
        {
            // Skip test if not running in admin mode
            if (!CurrentProcess.IsElevated())
            {
                Assert.Inconclusive("Test skipped because it requires admin privileges.");
            }

            // Arrange with json and no AppFileName defined
            var json = @"{
                ""Version"": ""1.2.0"",
                ""NbuildAppList"": [
                    {
                    ""Name"": ""nbuild"",
                    ""Version"": ""1.2.0"",
                    ""WebDownloadFile"": ""https://github.com/naz-hage/sdo/releases/download/$(Version)/sdo-$(Version).zip"",
                    ""DownloadedFile"": ""sdo-$(Version).zip"",
                    ""InstallCommand"": ""pwsh.exe"",
                    ""InstallArgs"": ""-Command Expand-Archive -Path sdo-$(Version).zip -DestinationPath $(InstallPath) -Force"",
                    ""InstallPath"": ""C:\\Temp\\nbuild2"",
                    ""UninstallCommand"": ""pwsh.exe"",
                    ""UninstallArgs"": ""-Command Remove-Item -Path '$(InstallPath)' -Recurse -Force""
                    }
                ]
            }";

            ResultHelper result;
            // Act
            try
            {
                result = Command.Install(json, null, null);
            }
            catch (Exception ex)
            {
                result = ResultHelper.Fail(-1, $"Invalid json input: {ex.Message}");
            }

            // Assert a failed json parsing is returned 
            Assert.IsFalse(result.IsSuccess());

            Assert.AreEqual("Invalid json input: AppFileName is required", result.GetFirstOutput().Trim(' '));
        }

        // Test method for install exception when WebDownloadFile is not defined
        [TestMethod()]
        public void InstallExceptionWebDownloadFileTest()
        {
            // Arrange with json and no WebDownloadFile defined
            var json = @"{
                ""Version"": ""1.2.0"",
                ""NbuildAppList"": [
                    {
                    ""Name"": ""nbuild"",
                    ""Version"": ""1.2.0"",
                    ""AppFileName"": ""sdo.exe"",
                    ""DownloadedFile"": ""sdo-$(Version).zip"",
                    ""InstallCommand"": ""pwsh.exe"",
                    ""InstallArgs"": ""-Command Expand-Archive -Path sdo-$(Version).zip -DestinationPath $(InstallPath) -Force"",
                    ""InstallPath"": ""C:\\Temp\\nbuild2""
                    }
                ]
            }";

            ResultHelper result;
            // Act
            try
            {
                result = Command.Install(json, null, null);
            }
            catch (Exception ex)
            {
                result = ResultHelper.Fail(-1, $"Invalid json input: {ex.Message}");
            }

            // Assert a failed json parsing is returned 
            Assert.IsFalse(result.IsSuccess());

            Assert.AreEqual("Invalid json input: WebDownloadFile is required", result.GetFirstOutput().Trim(' '));
        }

        // Test method for install exception when DownloadedFile is not defined
        [TestMethod()]
        public void InstallExceptionDownloadedFileTest()
        {
            // Skip test if not running in admin mode
            if (!CurrentProcess.IsElevated())
            {
                Assert.Inconclusive("Test skipped because it requires admin privileges.");
            }

            // Arrange with json and no DownloadedFile defined
            var json = @"{
                ""Version"": ""1.2.0"",
                ""NbuildAppList"": [
                    {
                    ""Name"": ""nbuild"",
                    ""Version"": ""1.2.0"",
                    ""AppFileName"": ""sdo.exe"",
                    ""WebDownloadFile"": ""https://github.com/naz-hage/sdo/releases/download/$(Version)/sdo-$(Version).zip"",
                    ""InstallCommand"": ""pwsh.exe"",
                    ""InstallArgs"": ""-Command Expand-Archive -Path sdo-$(Version).zip -DestinationPath $(InstallPath) -Force"",
                    ""InstallPath"": ""C:\\Temp\\nbuild2""
                    }
                ]
            }";

            ResultHelper result;
            // Act
            try
            {
                result = Command.Install(json, null, null);
            }
            catch (Exception ex)
            {
                result = ResultHelper.Fail(-1, $"Invalid json input: {ex.Message}");
            }

            // Assert a failed json parsing is returned 
            Assert.IsFalse(result.IsSuccess());

            Assert.AreEqual("Invalid json input: DownloadedFile is required", result.GetFirstOutput().Trim(' '));
        }

        // Test method for install exception when InstallCommand is not defined
        [TestMethod()]
        public void InstallExceptionInstallCommandTest()
        {
            // Skip test if not running in admin mode
            if (!CurrentProcess.IsElevated())
            {
                Assert.Inconclusive("Test skipped because it requires admin privileges.");
            }

            // Arrange with json and no InstallCommand defined
            var json = @"{
                ""Version"": ""1.2.0"",
                ""NbuildAppList"": [
                {
                ""Name"": ""nbuild"",
                ""Version"": ""1.2.0"",
                ""AppFileName"": ""sdo.exe"",
                ""WebDownloadFile"": ""https://github.com/naz-hage/sdo/releases/download/$(Version)/sdo-$(Version).zip"",
                ""DownloadedFile"": ""sdo-$(Version).zip"",
                ""InstallArgs"": ""-Command Expand-Archive -Path sdo-$(Version).zip -DestinationPath $(InstallPath) -Force"",
                ""InstallPath"": ""C:\\Temp\\nbuild2""
                    }
                ]
            }";

            ResultHelper result;
            // Act
            try
            {
                result = Command.Install(json, null, null);
            }
            catch (Exception ex)
            {
                result = ResultHelper.Fail(-1, $"Invalid json input: {ex.Message}");
            }

            // Assert a failed json parsing is returned 
            Assert.IsFalse(result.IsSuccess());

            Assert.AreEqual("Invalid json input: InstallCommand is required", result.GetFirstOutput());
        }

        // Test method for install exception when InstallArgs is not defined
        [TestMethod()]
        public void InstallExceptionInstallArgsTest()
        {
            // Skip test if not running in admin mode
            if (!CurrentProcess.IsElevated())
            {
                Assert.Inconclusive("Test skipped because it requires admin privileges.");
            }

            // Arrange with json and no InstallArgs defined
            var json = @"{
                ""Version"": ""1.2.0"",
                ""NbuildAppList"": [
                {
                ""Name"": ""nbuild"",
                ""Version"": ""1.2.0"",
                ""AppFileName"": ""sdo.exe"",
                ""WebDownloadFile"": ""https://github.com/naz-hage/sdo/releases/download/$(Version)/sdo-$(Version).zip"",
                ""DownloadedFile"": ""sdo-$(Version).zip"",
                ""InstallCommand"": ""pwsh.exe"",
                ""InstallPath"": ""C:\\Temp\\nbuild2""
                    }
                ]
            }";

            ResultHelper result;
            // Act
            try
            {
                result = Command.Install(json, null, null);
            }
            catch (Exception ex)
            {
                result = ResultHelper.Fail(-1, $"Invalid json input: {ex.Message}");
            }

            // Assert a failed json parsing is returned 
            Assert.IsFalse(result.IsSuccess());

            Assert.AreEqual("Invalid json input: InstallArgs is required", result.GetFirstOutput().Trim(' '));
        }

        // Test method for install exception when InstallPath is not defined
        [TestMethod()]
        public void InstallExceptionInstallPathTest()
        {
            // Skip test if not running in admin mode
            if (!CurrentProcess.IsElevated())
            {
                Assert.Inconclusive("Test skipped because it requires admin privileges.");
            }

            // Arrange with json and no InstallPath defined
            var json = @"{
                ""Version"": ""1.2.0"",
                ""NbuildAppList"": [
                {
                ""Name"": ""nbuild"",
                ""Version"": ""1.2.0"",
                ""AppFileName"": ""sdo.exe"",
                ""WebDownloadFile"": ""https://github.com/naz-hage/sdo/releases/download/$(Version)/sdo-$(Version).zip"",
                ""DownloadedFile"": ""sdo-$(Version).zip"",
                ""InstallCommand"": ""pwsh.exe"",
                ""InstallArgs"": ""-Command Expand-Archive -Path sdo-$(Version).zip -DestinationPath $(InstallPath) -Force""
                    }
                ]
            }";

            ResultHelper result;
            // Act
            try
            {
                result = Command.Install(json, null, null);
            }
            catch (Exception ex)
            {
                result = ResultHelper.Fail(-1, $"Invalid json input: {ex.Message}");
            }

            // Assert a failed json parsing is returned 
            Assert.IsFalse(result.IsSuccess());

            Assert.AreEqual("Invalid json input: InstallPath is required", result.GetFirstOutput());
        }


        [TestMethod]
        public void Download_PrivateAsset_NotFound()
        {
            // Arrange
            SetupTestModeFlag();
            var json = @"{
                ""Version"": ""1.2.0"",
                ""NbuildAppList"": [
                {
                ""Name"": ""private-app"",
                ""Version"": ""0.0.0"",
                ""AppFileName"": ""private.zip"",
                ""WebDownloadFile"": ""https://github.com/naz-hage/this-repo-does-not-exist/releases/download/0.0.0/0.0.0.zip"",
                ""DownloadedFile"": ""0.0.0.zip"",
                ""InstallCommand"": ""pwsh.exe"",
                ""InstallArgs"": ""-Command Write-Output 'noop'"",
                ""InstallPath"": ""C:\\Temp\\nbuild2"",
                ""UninstallCommand"": ""pwsh.exe"",
                ""UninstallArgs"": ""-Command Write-Output 'noop'""
                }
            ]
            }";

            // Act
            var result = Command.Download(json, true);

            // Assert - should return a failure result but not throw
            Assert.IsFalse(result.IsSuccess());

            // teardown
            TeardownTestModeFlag();
        }

        [TestMethod]
        public void GetAppsFromCurrentDirectory_FindsAppByName()
        {
            // Arrange
            var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(tempDir);
            var originalDir = Directory.GetCurrentDirectory();

            try
            {
                Directory.SetCurrentDirectory(tempDir);

                // Create a test JSON file
                var jsonContent = @"{
                    ""Version"": ""1.2.0"",
                    ""NbuildAppList"": [
                        {
                            ""Name"": ""testapp"",
                            ""Version"": ""1.0.0"",
                            ""AppFileName"": ""testapp.exe"",
                            ""WebDownloadFile"": ""https://example.com/testapp.zip"",
                            ""DownloadedFile"": ""testapp.zip"",
                            ""InstallCommand"": ""echo"",
                            ""InstallArgs"": ""installed"",
                            ""InstallPath"": ""C:\\Temp\\testapp"",
                            ""UninstallCommand"": ""echo"",
                            ""UninstallArgs"": ""uninstalled""
                        }
                    ]
                }";
                File.WriteAllText("apps.yaml", jsonContent);

                // Act
                var apps = Command.GetAppsFromCurrentDirectory("testapp", null, out var availableApps);

                // Assert
                Assert.AreEqual(1, apps.Count);
                Assert.AreEqual("testapp", apps[0].Name);
                Assert.AreEqual("1.0.0", apps[0].Version);
            }
            finally
            {
                Directory.SetCurrentDirectory(originalDir);
                Directory.Delete(tempDir, true);
            }
        }

        [TestMethod]
        public void GetAppsFromCurrentDirectory_FindsAppByNameAndVersion()
        {
            // Arrange
            var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(tempDir);
            var originalDir = Directory.GetCurrentDirectory();

            try
            {
                Directory.SetCurrentDirectory(tempDir);

                // Create test JSON file with app
                var jsonContent = @"{
                    ""Version"": ""1.2.0"",
                    ""NbuildAppList"": [
                        {
                            ""Name"": ""testapp"",
                            ""Version"": ""1.0.0"",
                            ""AppFileName"": ""testapp.exe"",
                            ""WebDownloadFile"": ""https://example.com/testapp.zip"",
                            ""DownloadedFile"": ""testapp.zip"",
                            ""InstallCommand"": ""echo"",
                            ""InstallArgs"": ""installed"",
                            ""InstallPath"": ""C:\\Temp\\testapp"",
                            ""UninstallCommand"": ""echo"",
                            ""UninstallArgs"": ""uninstalled""
                        }
                    ]
                }";
                File.WriteAllText("apps.yaml", jsonContent);

                // Act - version parameter should override the JSON version
                var apps = Command.GetAppsFromCurrentDirectory("testapp", "2.0.0", out var availableApps);

                // Assert
                Assert.AreEqual(1, apps.Count);
                Assert.AreEqual("testapp", apps[0].Name);
                Assert.AreEqual("2.0.0", apps[0].Version); // Version should be overridden
            }
            finally
            {
                Directory.SetCurrentDirectory(originalDir);
                Directory.Delete(tempDir, true);
            }
        }

        [TestMethod]
        public void GetAppsFromCurrentDirectory_FindsAppInYamlAndOverridesVersion()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(tempDir);
            var originalDir = Directory.GetCurrentDirectory();

            try
            {
                Directory.SetCurrentDirectory(tempDir);
                var yamlPath = Path.Combine(tempDir, "apps.yaml");
                var yamlContent = """
                    Version: "1.2.0"
                    NbuildAppList:
                      - Name: "testapp"
                        Version: "1.0.0"
                        AppFileName: "$(InstallPath)\\testapp.exe"
                        WebDownloadFile: "https://example.com/$(Name)-$(Version).zip"
                        DownloadedFile: "$(Name)-$(Version).zip"
                        InstallCommand: "echo"
                        InstallArgs: "installed"
                        InstallPath: 'C:\\Temp\\testapp'
                        UninstallCommand: "echo"
                        UninstallArgs: "uninstalled"
                    """;
                File.WriteAllText(yamlPath, yamlContent);

                var apps = Command.GetAppsFromCurrentDirectory("testapp", "2.0.0", out _, yamlPath);

                Assert.AreEqual(1, apps.Count);
                Assert.AreEqual("2.0.0", apps[0].Version);
                Assert.AreEqual("https://example.com/testapp-2.0.0.zip", apps[0].WebDownloadFile);
                Assert.AreEqual("testapp-2.0.0.zip", apps[0].DownloadedFile);
            }
            finally
            {
                Directory.SetCurrentDirectory(originalDir);
                Directory.Delete(tempDir, true);
            }
        }

        [TestMethod]
        [DataRow("1.0.0", true)]
        [DataRow("7.26.9", false)]
        public void GetAppsFromCurrentDirectory_VersionOverrideOnlyUsesMatchingManifestHash(
            string requestedVersion, bool alreadyInstalled)
        {
            var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(tempDir);
            var appPath = Path.Combine(tempDir, "home.bin");
            var manifestPath = Path.Combine(tempDir, "apps.yaml");
            File.WriteAllText(appPath, "installed version");
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(appPath)));
            File.WriteAllText(manifestPath, $$"""
                Version: '1.2.0'
                NbuildAppList:
                  - Name: home
                    Version: '1.0.0'
                    AppFileName: '{{appPath}}'
                    WebDownloadFile: https://example.com/home-$(Version).zip
                    DownloadedFile: home-$(Version).zip
                    InstallCommand: cmd.exe
                    InstallArgs: /c exit 0
                    InstallPath: '{{tempDir}}'
                    UninstallCommand: cmd.exe
                    UninstallArgs: /c exit 0
                    StoredHash: '{{hash}}'
                """);

            try
            {
                var app = Command.GetAppsFromCurrentDirectory("home", requestedVersion, out _, manifestPath).Single();

                Assert.AreEqual($"https://example.com/home-{requestedVersion}.zip", app.WebDownloadFile);
                Assert.AreEqual(alreadyInstalled, Command.IsAppVersionGreaterOrEqual(app));
                Assert.AreEqual(alreadyInstalled ? hash : null, app.StoredHash);
            }
            finally
            {
                File.Delete(manifestPath);
                File.Delete(appPath);
                Directory.Delete(tempDir);
            }
        }

        [TestMethod]
        [DataRow("1.0.0", true)]
        [DataRow("7.26.9", false)]
        public void ApplyAppVersion_LatestOnlyUsesMatchingManifestHash(string latestVersion, bool alreadyInstalled)
        {
            var appPath = Path.Combine(Path.GetTempPath(), $"sdo-app-{Guid.NewGuid():N}.bin");
            File.WriteAllText(appPath, "installed version");
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(appPath)));
            var app = new NbuildApp
            {
                Name = "home",
                Version = "1.0.0",
                AppFileName = appPath,
                WebDownloadFile = "https://example.com/home-1.0.0.zip",
                StoredHash = hash
            };

            try
            {
                Command.ApplyAppVersion(app, latestVersion);

                Assert.AreEqual($"https://example.com/home-{latestVersion}.zip", app.WebDownloadFile);
                Assert.AreEqual(alreadyInstalled, Command.IsAppVersionGreaterOrEqual(app));
                Assert.AreEqual(alreadyInstalled ? hash : null, app.StoredHash);
            }
            finally
            {
                File.Delete(appPath);
            }
        }

        [TestMethod]
        public async Task InstallLatest_DryRun_DiscoversNewerVersionDespiteManifestHash()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(tempDir);
            var appPath = Path.Combine(tempDir, "home.bin");
            var manifestPath = Path.Combine(tempDir, "apps.yaml");
            File.WriteAllText(appPath, "installed version");
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(appPath)));
            var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            File.WriteAllText(manifestPath, $$"""
                Version: '1.2.0'
                NbuildAppList:
                  - Name: home
                    Version: '2.0.0'
                    AppFileName: '{{appPath}}'
                    WebDownloadFile: http://127.0.0.1:{{port}}/home.zip
                    DownloadedFile: home.zip
                    InstallCommand: cmd.exe
                    InstallArgs: /c exit 0
                    InstallPath: '{{tempDir}}'
                    UninstallCommand: cmd.exe
                    UninstallArgs: /c exit 0
                    StoredHash: '{{hash}}'
                """);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var responseTask = Task.Run(async () =>
            {
                using var client = await listener.AcceptTcpClientAsync(timeout.Token);
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
                string? line;
                do
                {
                    line = await reader.ReadLineAsync(timeout.Token);
                }
                while (!string.IsNullOrEmpty(line));
                var response = System.Text.Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Disposition: attachment; filename=\"home-7.26.9.zip\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(response, timeout.Token);
            });
            var originalOut = Console.Out;
            using var output = new StringWriter();
            Console.SetOut(output);

            try
            {
                var result = Command.InstallLatest(manifestPath, "home", null, dryRun: true, latest: true);

                await responseTask;
                Assert.IsTrue(result.IsSuccess(), string.Join("; ", result.Output));
                StringAssert.Contains(output.ToString(), "would update app 'home' from 2.0.0 to 7.26.9");
            }
            finally
            {
                Console.SetOut(originalOut);
                listener.Stop();
                File.Delete(manifestPath);
                File.Delete(appPath);
                Directory.Delete(tempDir);
            }
        }

        [TestMethod]
        public void GetAppsFromCurrentDirectory_UsesOnlyExplicitJsonWhenProvided()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(tempDir);
            var originalDir = Directory.GetCurrentDirectory();

            try
            {
                Directory.SetCurrentDirectory(tempDir);
                var explicitJson = Path.Combine(tempDir, "custom-apps.json");
                File.WriteAllText(explicitJson, CreateAppManifest("testapp", "1.0.0"));
                File.WriteAllText("apps.yaml", CreateAppManifest("testapp", "2.0.0"));

                var explicitApps = Command.GetAppsFromCurrentDirectory("testapp", "3.0.0", out _, explicitJson);

                Assert.AreEqual(1, explicitApps.Count);
                Assert.AreEqual("3.0.0", explicitApps[0].Version);

                File.WriteAllText(explicitJson, CreateAppManifest("otherapp", "1.0.0"));
                var fallbackApps = Command.GetAppsFromCurrentDirectory("testapp", null, out var availableApps, explicitJson);

                Assert.AreEqual(0, fallbackApps.Count);
                CollectionAssert.DoesNotContain(availableApps, "testapp - Version: 2.0.0");
                CollectionAssert.Contains(availableApps, "otherapp - Version: 1.0.0");
            }
            finally
            {
                Directory.SetCurrentDirectory(originalDir);
                Directory.Delete(tempDir, true);
            }
        }

        private static string CreateAppManifest(string name, string version)
        {
            return $$"""
            {
                "Version": "1.2.0",
                "NbuildAppList": [
                    {
                        "Name": "{{name}}",
                        "Version": "{{version}}",
                        "AppFileName": "testapp.exe",
                        "WebDownloadFile": "https://example.com/testapp.zip",
                        "DownloadedFile": "testapp.zip",
                        "InstallCommand": "echo",
                        "InstallArgs": "installed",
                        "InstallPath": "C:\\Temp\\testapp",
                        "UninstallCommand": "echo",
                        "UninstallArgs": "uninstalled"
                    }
                ]
            }
            """;
        }

        [TestMethod]
        public void GetAppsFromCurrentDirectory_ThrowsOnMultipleAppsWithSameName()
        {
            // Arrange
            var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(tempDir);
            var originalDir = Directory.GetCurrentDirectory();

            try
            {
                Directory.SetCurrentDirectory(tempDir);
                // Create a single apps.yaml with both versions of the same app
                var jsonContentFinal = @"{
                    ""Version"": ""1.2.0"",
                    ""NbuildAppList"": [
                        {
                            ""Name"": ""testapp"",
                            ""Version"": ""1.0.0"",
                            ""AppFileName"": ""testapp.exe"",
                            ""WebDownloadFile"": ""https://example.com/testapp.zip"",
                            ""DownloadedFile"": ""testapp.zip"",
                            ""InstallCommand"": ""echo"",
                            ""InstallArgs"": ""installed"",
                            ""InstallPath"": ""C:\\Temp\\testapp"",
                            ""UninstallCommand"": ""echo"",
                            ""UninstallArgs"": ""uninstalled""
                        },
                        {
                            ""Name"": ""testapp"",
                            ""Version"": ""2.0.0"",
                            ""AppFileName"": ""testapp.exe"",
                            ""WebDownloadFile"": ""https://example.com/testapp.zip"",
                            ""DownloadedFile"": ""testapp.zip"",
                            ""InstallCommand"": ""echo"",
                            ""InstallArgs"": ""installed"",
                            ""InstallPath"": ""C:\\Temp\\testapp"",
                            ""UninstallCommand"": ""echo"",
                            ""UninstallArgs"": ""uninstalled""
                        }
                    ]
                }";
                File.WriteAllText("apps.yaml", jsonContentFinal);

                // Act & Assert - should fail because multiple apps with same name exist without version specified
                try
                {
                    Command.GetAppsFromCurrentDirectory("testapp", null, out var availableApps);
                    Assert.Fail("Expected ArgumentException to be thrown");
                }
                catch (ArgumentException ex)
                {
                    Assert.IsTrue(ex.Message.Contains("Multiple apps found with name 'testapp'"));
                    Assert.IsTrue(ex.Message.Contains("Please specify a version"));
                }
            }
            finally
            {
                Directory.SetCurrentDirectory(originalDir);
                Directory.Delete(tempDir, true);
            }
        }

        [TestMethod]
        public void GetAppsFromCurrentDirectory_HandlesUnsupportedVersionGracefully()
        {
            // Arrange
            var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(tempDir);
            var originalDir = Directory.GetCurrentDirectory();

            try
            {
                Directory.SetCurrentDirectory(tempDir);

                // Create apps.yaml with unsupported version - this file will be skipped
                var jsonContentBadVersion = @"{
                    ""Version"": ""99.0.0"",
                    ""NbuildAppList"": [
                        {
                            ""Name"": ""badapp"",
                            ""Version"": ""1.0.0"",
                            ""AppFileName"": ""badapp.exe"",
                            ""WebDownloadFile"": ""https://example.com/badapp.zip"",
                            ""DownloadedFile"": ""badapp.zip"",
                            ""InstallCommand"": ""echo"",
                            ""InstallArgs"": ""installed"",
                            ""InstallPath"": ""C:\\Temp\\badapp"",
                            ""UninstallCommand"": ""echo"",
                            ""UninstallArgs"": ""uninstalled""
                        }
                    ]
                }";
                File.WriteAllText("apps.yaml", jsonContentBadVersion);

                // Act - when apps.yaml has unsupported version, it is skipped
                var apps = Command.GetAppsFromCurrentDirectory("anyapp", null, out var availableApps);

                // Assert - should return empty because the only file has unsupported version (gets skipped)
                Assert.AreEqual(0, apps.Count);
            }
            finally
            {
                Directory.SetCurrentDirectory(originalDir);
                Directory.Delete(tempDir, true);
            }
        }

        [TestMethod]
        public void GetAppsFromCurrentDirectory_ReturnsEmptyWhenNoMatch()
        {
            // Arrange
            var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(tempDir);
            var originalDir = Directory.GetCurrentDirectory();

            try
            {
                Directory.SetCurrentDirectory(tempDir);

                // Create a test JSON file
                var jsonContent = @"{
                    ""Version"": ""1.2.0"",
                    ""NbuildAppList"": [
                        {
                            ""Name"": ""testapp"",
                            ""Version"": ""1.0.0"",
                            ""AppFileName"": ""testapp.exe"",
                            ""WebDownloadFile"": ""https://example.com/testapp.zip"",
                            ""DownloadedFile"": ""testapp.zip"",
                            ""InstallCommand"": ""echo"",
                            ""InstallArgs"": ""installed"",
                            ""InstallPath"": ""C:\\Temp\\testapp"",
                            ""UninstallCommand"": ""echo"",
                            ""UninstallArgs"": ""uninstalled""
                        }
                    ]
                }";
                File.WriteAllText("apps.yaml", jsonContent);

                // Act
                var apps = Command.GetAppsFromCurrentDirectory("nonexistent", null, out var availableApps);

                // Assert
                Assert.AreEqual(0, apps.Count);
            }
            finally
            {
                Directory.SetCurrentDirectory(originalDir);
                Directory.Delete(tempDir, true);
            }
        }

        [TestMethod()]
        public void GetAppsFromCurrentDirectory_PopulatesAvailableAppsWhenNoMatch()
        {
            // Arrange
            var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(tempDir);
            var originalDir = Directory.GetCurrentDirectory();

            try
            {
                Directory.SetCurrentDirectory(tempDir);

                // Create test JSON files with multiple apps
                var jsonContent = @"{
                    ""Version"": ""1.2.0"",
                    ""NbuildAppList"": [
                        {
                            ""Name"": ""nodejs"",
                            ""Version"": ""22.0.0"",
                            ""AppFileName"": ""node.exe"",
                            ""WebDownloadFile"": ""https://example.com/node.zip"",
                            ""DownloadedFile"": ""node.zip"",
                            ""InstallCommand"": ""echo"",
                            ""InstallArgs"": ""installed"",
                            ""InstallPath"": ""C:\\apps\\nodejs"",
                            ""UninstallCommand"": ""echo"",
                            ""UninstallArgs"": ""uninstalled""
                        },
                        {
                            ""Name"": ""python"",
                            ""Version"": ""3.14.0"",
                            ""AppFileName"": ""python.exe"",
                            ""WebDownloadFile"": ""https://example.com/python.zip"",
                            ""DownloadedFile"": ""python.zip"",
                            ""InstallCommand"": ""echo"",
                            ""InstallArgs"": ""installed"",
                            ""InstallPath"": ""C:\\apps\\python"",
                            ""UninstallCommand"": ""echo"",
                            ""UninstallArgs"": ""uninstalled""
                        }
                    ]
                }";
                File.WriteAllText("apps.yaml", jsonContent);

                // Act - Use a unique app name that definitely doesn't exist in any system-wide ntools.json
                var apps = Command.GetAppsFromCurrentDirectory("zzz-test-nonexistent-app-xyz", null, out var availableApps);

                // Assert
                Assert.AreEqual(0, apps.Count, "Should find no apps");
                Assert.IsTrue(availableApps.Count >= 2, "Should return list of available apps from current directory (may include program files apps)");
                Assert.IsTrue(availableApps.Any(x => x.Contains("nodejs")), "Available apps should contain nodejs");
                Assert.IsTrue(availableApps.Any(x => x.Contains("python")), "Available apps should contain python");
                Assert.IsTrue(availableApps.Any(x => x.Contains("22.0.0")), "Available apps should contain nodejs version");
                Assert.IsTrue(availableApps.Any(x => x.Contains("3.14.0")), "Available apps should contain python version");
            }
            finally
            {
                Directory.SetCurrentDirectory(originalDir);
                Directory.Delete(tempDir, true);
            }
        }

        [TestMethod()]
        public void Install_WithNameNotFound_DisplaysAvailableApps()
        {
            // Skip test if not running in admin mode
            if (!CurrentProcess.IsElevated())
            {
                Assert.Inconclusive("Test skipped because it requires admin privileges.");
            }

            // Arrange
            var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(tempDir);
            var originalDir = Directory.GetCurrentDirectory();

            try
            {
                Directory.SetCurrentDirectory(tempDir);

                // Create test JSON file
                var jsonContent = @"{
                    ""Version"": ""1.2.0"",
                    ""NbuildAppList"": [
                        {
                            ""Name"": ""nodejs"",
                            ""Version"": ""22.0.0"",
                            ""AppFileName"": ""node.exe"",
                            ""WebDownloadFile"": ""https://example.com/node.zip"",
                            ""DownloadedFile"": ""node.zip"",
                            ""InstallCommand"": ""echo"",
                            ""InstallArgs"": ""installed"",
                            ""InstallPath"": ""C:\\apps\\nodejs"",
                            ""UninstallCommand"": ""echo"",
                            ""UninstallArgs"": ""uninstalled""
                        }
                    ]
                }";
                File.WriteAllText("apps.yaml", jsonContent);

                // Act - Use dryRun=false to trigger the actual logic
                var result = Command.Install(null, "nonexistent-app", null, false, false);

                // Assert
                Assert.IsFalse(result.IsSuccess());
                var errorOutput = result.GetFirstOutput();
                Assert.IsTrue(errorOutput.Contains("No apps found matching 'nonexistent-app'"));
                Assert.IsTrue(errorOutput.Contains("Available applications"));
                Assert.IsTrue(errorOutput.Contains("nodejs"));
                Assert.IsTrue(errorOutput.Contains("22.0.0"));
            }
            finally
            {
                Directory.SetCurrentDirectory(originalDir);
                Directory.Delete(tempDir, true);
            }
        }
    }
}
