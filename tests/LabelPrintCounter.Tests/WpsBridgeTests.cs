using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using LabelPrintCounter.Windows.Office;
using LabelPrintCounter.Windows.WpsBridge;

namespace LabelPrintCounter.Tests;

public sealed class WpsBridgeTests
{
    [Fact]
    public void Installer_InstallsAddinAndPublishEntry_PreservingOtherPlugins()
    {
        var root = CreateTempDirectory("wps-addin");
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(
                Path.Combine(root, "publish.xml"),
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <jsplugins>
                  <jsplugin name="other-addon" type="et" url="other_" enable="enable_dev"/>
                </jsplugins>
                """,
                new UTF8Encoding(false));

            var first = WpsAddinInstaller.Install(52731, root);
            Assert.True(first.Success, first.Message);
            Assert.True(first.Changed);
            Assert.True(File.Exists(Path.Combine(root, "labelprintcounterbridge_", "manifest.xml")));
            Assert.True(File.Exists(Path.Combine(root, "labelprintcounterbridge_", "ribbon.xml")));
            var mainJs = File.ReadAllText(Path.Combine(root, "labelprintcounterbridge_", "js", "main.js"));
            Assert.Contains("127.0.0.1:52731/office-context", mainJs);
            Assert.DoesNotContain("__BRIDGE_PORT__", mainJs);

            var publish = XDocument.Load(Path.Combine(root, "publish.xml"));
            var plugins = publish.Root!.Elements("jsplugin").ToList();
            Assert.Contains(plugins, element => (string?)element.Attribute("name") == "other-addon");
            var ours = Assert.Single(plugins, element =>
                string.Equals((string?)element.Attribute("name"), WpsAddinInstaller.AddinName, StringComparison.OrdinalIgnoreCase));
            Assert.Equal("et", (string?)ours.Attribute("type"));
            Assert.Equal(WpsAddinInstaller.PublishEntryUrl, (string?)ours.Attribute("url"));
            Assert.Equal("enable_dev", (string?)ours.Attribute("enable"));

            var second = WpsAddinInstaller.Install(52731, root);
            Assert.True(second.Success, second.Message);
            Assert.False(second.Changed);

            var changedPort = WpsAddinInstaller.Install(52732, root);
            Assert.True(changedPort.Success, changedPort.Message);
            Assert.True(changedPort.Changed);
            Assert.Contains(
                "127.0.0.1:52732/office-context",
                File.ReadAllText(Path.Combine(root, "labelprintcounterbridge_", "js", "main.js")));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void Installer_MalformedPublishXml_DoesNotOverwriteIt()
    {
        var root = CreateTempDirectory("wps-addin-badxml");
        try
        {
            const string malformed = "<jsplugins><broken>";
            var publishPath = Path.Combine(root, "publish.xml");
            File.WriteAllText(publishPath, malformed, new UTF8Encoding(false));

            var result = WpsAddinInstaller.Install(52731, root);

            Assert.False(result.Success);
            Assert.Contains("publish.xml", result.Message);
            Assert.Equal(malformed, File.ReadAllText(publishPath));
        }
        finally
        {
            TryDelete(root);
        }
    }

    [Fact]
    public void Installer_WhenUpdateWriteFailsButExistingAddinPresent_KeepsAddinUsable()
    {
        var root = CreateTempDirectory("wps-addin-readonly");
        var mainJsPath = Path.Combine(root, "labelprintcounterbridge_", "js", "main.js");
        try
        {
            var first = WpsAddinInstaller.Install(52731, root);
            Assert.True(first.Success, first.Message);

            // 模拟受限环境：已有加载项仍在，但程序无权覆盖 main.js（安全策略拒绝写入 AppData）。
            File.WriteAllText(mainJsPath, "// existing add-in", new UTF8Encoding(false));
            File.SetAttributes(mainJsPath, FileAttributes.ReadOnly);

            var result = WpsAddinInstaller.Install(52732, root);

            Assert.True(result.Success, result.Message);
            Assert.False(result.Changed);
            Assert.Contains("现有 WPS 桥接加载项可用", result.Message);
            Assert.True(File.Exists(Path.Combine(root, "labelprintcounterbridge_", "manifest.xml")));
            Assert.True(File.Exists(Path.Combine(root, "labelprintcounterbridge_", "ribbon.xml")));
            Assert.True(File.Exists(Path.Combine(root, "publish.xml")));
        }
        finally
        {
            try
            {
                if (File.Exists(mainJsPath))
                {
                    File.SetAttributes(mainJsPath, FileAttributes.Normal);
                }
            }
            catch
            {
            }

            TryDelete(root);
        }
    }

    [Fact]
    public async Task BridgeService_AcceptsLoopbackContext_AndRecordsSnapshot()
    {
        var root = CreateTempDirectory("wps-bridge");
        var tracker = new OfficeContextTracker(TimeSpan.FromMilliseconds(100), TimeSpan.FromMinutes(2));
        try
        {
            using var service = new WpsBridgeService(
                tracker,
                log: null,
                jsAddonsDirectory: root,
                forceWpsDetected: true);
            // 用空闲端口隔离：真实 WPS 加载项可能正持续向默认端口上报，避免测试误收本机 WPS 上下文。
            service.Start(GetFreeLoopbackPort());
            var status = service.GetStatus();
            Assert.True(status.IsRunning, status.ServerError);
            Assert.True(status.AddinInstalled);
            Assert.True(status.Port > 0);

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var payload = """
                {"bridgeId":"labelprintcounterbridge","workbookName":"标签模板.xlsx","workbookFullName":"C:\\标签模板.xlsx","sheetName":"产品甲OK"}
                """;
            using var content = new StringContent(payload, Encoding.UTF8, "text/plain");
            using var response = await client.PostAsync(
                $"http://127.0.0.1:{status.Port}/office-context",
                content);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

            var deadline = DateTime.UtcNow.AddSeconds(3);
            WpsBridgeStatus? latest = null;
            while (DateTime.UtcNow < deadline)
            {
                latest = service.GetStatus();
                if (latest.ContextsReceived > 0)
                {
                    break;
                }

                await Task.Delay(50);
            }

            Assert.NotNull(latest);
            Assert.Equal(1, latest!.ContextsReceived);
            Assert.Equal("标签模板.xlsx", latest.LastWorkbookName);
            Assert.Equal("产品甲OK", latest.LastSheetName);
            var snapshot = Assert.Single(tracker.GetSnapshots());
            Assert.Equal("WPS-Bridge", snapshot.ProgramId);
            Assert.Equal("产品甲OK", snapshot.ActiveSheetName);

            using var imageResponse = await client.GetAsync(
                $"http://127.0.0.1:{status.Port}/office-context" +
                "?bridgeId=labelprintcounterbridge&workbookName=" + Uri.EscapeDataString("标签模板.xlsx") +
                "&sheetName=" + Uri.EscapeDataString("产品BOK"));
            Assert.Equal(HttpStatusCode.OK, imageResponse.StatusCode);
            Assert.Equal("image/gif", imageResponse.Content.Headers.ContentType?.MediaType);
            deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline)
            {
                latest = service.GetStatus();
                if (latest.ContextsReceived >= 2)
                {
                    break;
                }

                await Task.Delay(50);
            }

            Assert.Equal(2, latest!.ContextsReceived);
            Assert.Equal("产品BOK", latest.LastSheetName);
        }
        finally
        {
            tracker.Dispose();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task BridgeService_MultiSelectedSheets_RecordsSelectedOrderForTemplateBatchMapping()
    {
        var root = CreateTempDirectory("wps-bridge-sheets");
        var tracker = new OfficeContextTracker(TimeSpan.FromMilliseconds(100), TimeSpan.FromMinutes(2));
        try
        {
            using var service = new WpsBridgeService(
                tracker,
                log: null,
                jsAddonsDirectory: root,
                forceWpsDetected: true);
            service.Start(GetFreeLoopbackPort());
            var status = service.GetStatus();
            Assert.True(status.IsRunning, status.ServerError);

            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var selected = Uri.EscapeDataString("[\"产品甲OK\",\"产品乙OK\"]");
            using var imageResponse = await client.GetAsync(
                $"http://127.0.0.1:{status.Port}/office-context" +
                "?bridgeId=labelprintcounterbridge&workbookName=" + Uri.EscapeDataString("多表标签.xlsx") +
                "&sheetName=" + Uri.EscapeDataString("产品甲OK") +
                "&selectedSheets=" + selected);
            Assert.Equal(HttpStatusCode.OK, imageResponse.StatusCode);

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline && tracker.GetSnapshots().Count == 0)
            {
                await Task.Delay(50);
            }

            var snapshot = Assert.Single(tracker.GetSnapshots());
            Assert.Equal("产品甲OK", snapshot.ActiveSheetName);
            Assert.Equal(new[] { "产品甲OK", "产品乙OK" }, snapshot.EffectiveSelectedSheets.Select(sheet => sheet.Name).ToArray());
        }
        finally
        {
            tracker.Dispose();
            TryDelete(root);
        }
    }

    [Fact]
    public async Task BridgeService_RejectsForeignOrigin_AndEchoesLoopbackOrigin()
    {
        var root = CreateTempDirectory("wps-bridge-origin");
        var tracker = new OfficeContextTracker(TimeSpan.FromMilliseconds(100), TimeSpan.FromMinutes(2));
        try
        {
            using var service = new WpsBridgeService(
                tracker,
                log: null,
                jsAddonsDirectory: root,
                forceWpsDetected: true);
            service.Start(GetFreeLoopbackPort());
            var status = service.GetStatus();
            Assert.True(status.IsRunning, status.ServerError);
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var payload = """
                {"bridgeId":"labelprintcounterbridge","workbookName":"标签模板.xlsx","workbookFullName":"C:\\标签模板.xlsx","sheetName":"OriginTest"}
                """;

            using (var evil = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{status.Port}/office-context"))
            {
                evil.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
                evil.Content = new StringContent(payload, Encoding.UTF8, "text/plain");
                using var evilResponse = await client.SendAsync(evil);
                Assert.Equal(HttpStatusCode.Forbidden, evilResponse.StatusCode);
                Assert.False(evilResponse.Headers.Contains("Access-Control-Allow-Origin"));
            }

            await Task.Delay(250);
            Assert.Equal(0, service.GetStatus().ContextsReceived);

            using (var allowed = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{status.Port}/office-context"))
            {
                allowed.Headers.TryAddWithoutValidation("Origin", "http://127.0.0.1:52731");
                allowed.Content = new StringContent(payload, Encoding.UTF8, "text/plain");
                using var allowedResponse = await client.SendAsync(allowed);
                Assert.Equal(HttpStatusCode.NoContent, allowedResponse.StatusCode);
                Assert.Contains("http://127.0.0.1:52731",
                    allowedResponse.Headers.GetValues("Access-Control-Allow-Origin"));
            }
        }
        finally
        {
            tracker.Dispose();
            TryDelete(root);
        }
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string CreateTempDirectory(string tag)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "test-temp", $"{tag}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }
}
