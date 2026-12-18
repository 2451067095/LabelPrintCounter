using System.Globalization;
using System.Reflection;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace LabelPrintCounter.Windows.WpsBridge;

/// <summary>
/// 将内置的 WPS 加载项（清单、功能区、桥接脚本）安装到当前用户的 WPS jsaddons 目录，
/// 并在 publish.xml 中注册/更新加载项；不覆盖其他已有加载项。
/// </summary>
public static class WpsAddinInstaller
{
    public const string AddinName = "labelprintcounterbridge";
    public const string AddinFolderName = AddinName + "_";
    public const string PublishEntryUrl = AddinFolderName + "/";
    public const string BridgeId = AddinName;

    private const string ManifestResource = "LabelPrintCounter.Windows.WpsBridge.Addin.manifest.xml";
    private const string RibbonResource = "LabelPrintCounter.Windows.WpsBridge.Addin.ribbon.xml";
    private const string MainJsResource = "LabelPrintCounter.Windows.WpsBridge.Addin.main.js";

    /// <summary>当前用户 WPS 加载项目录：%APPDATA%\kingsoft\wps\jsaddons。</summary>
    public static string DefaultJsAddonsDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "kingsoft",
            "wps",
            "jsaddons");

    public static WpsAddinInstallResult Install(int port, string? jsAddonsDirectory = null)
    {
        var root = string.IsNullOrWhiteSpace(jsAddonsDirectory)
            ? DefaultJsAddonsDirectory
            : jsAddonsDirectory;
        var addinDirectory = Path.Combine(root, AddinFolderName);
        var publishXmlPath = Path.Combine(root, "publish.xml");

        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(addinDirectory, "js"));

            var changed = false;
            changed |= WriteIfChanged(
                Path.Combine(addinDirectory, "manifest.xml"),
                ReadResource(ManifestResource));
            changed |= WriteIfChanged(
                Path.Combine(addinDirectory, "ribbon.xml"),
                ReadResource(RibbonResource));
            changed |= WriteIfChanged(
                Path.Combine(addinDirectory, "js", "main.js"),
                ReadResource(MainJsResource).Replace(
                    "__BRIDGE_PORT__",
                    port.ToString(CultureInfo.InvariantCulture),
                    StringComparison.Ordinal));
            changed |= MergePublishXml(publishXmlPath);

            var message = changed
                ? "已安装/更新 WPS 模板识别桥接，请重启 WPS 后生效。"
                : "WPS 模板识别桥接已安装；若尚未生效，请重启 WPS。";
            return new WpsAddinInstallResult(true, changed, message, addinDirectory, publishXmlPath);
        }
        catch (Exception ex)
        {
            // 受限环境（安全软件/权限策略禁止程序写 %APPDATA%）下无法更新加载项，但之前安装的加载项可能仍然可用。
            // 此时不要误报“未安装”，否则首次向导/设置页会显示桥接不可用、修复也永远失败；继续使用现有加载项并给出提示。
            if (HasUsableExistingInstall(addinDirectory, publishXmlPath))
            {
                return new WpsAddinInstallResult(
                    true,
                    false,
                    "现有 WPS 桥接加载项可用，但本次更新失败：" + ex.Message +
                    "（继续使用现有加载项；如需更新，请以管理员身份运行或在安全软件中信任本程序）",
                    addinDirectory,
                    publishXmlPath);
            }

            return new WpsAddinInstallResult(
                false,
                false,
                "安装 WPS 桥接失败：" + ex.Message,
                addinDirectory,
                publishXmlPath);
        }
    }

    private static bool HasUsableExistingInstall(string addinDirectory, string publishXmlPath)
    {
        try
        {
            if (!File.Exists(Path.Combine(addinDirectory, "manifest.xml")) ||
                !File.Exists(Path.Combine(addinDirectory, "ribbon.xml")) ||
                !File.Exists(Path.Combine(addinDirectory, "js", "main.js")) ||
                !File.Exists(publishXmlPath))
            {
                return false;
            }

            // publish.xml 必须仍包含我们的加载项条目，避免把未注册的残留文件误判为可用。
            var publish = File.ReadAllText(publishXmlPath);
            return publish.Contains(AddinFolderName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string ReadResource(string name)
    {
        var assembly = typeof(WpsAddinInstaller).Assembly;
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException("未找到内置 WPS 加载项资源：" + name);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static bool WriteIfChanged(string path, string content)
    {
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        if (File.Exists(path))
        {
            try
            {
                if (File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                {
                    return false;
                }
            }
            catch
            {
                // 读失败时按需要重写处理。
            }
        }

        File.WriteAllBytes(path, bytes);
        return true;
    }

    private static bool MergePublishXml(string publishXmlPath)
    {
        XDocument document;
        var exists = File.Exists(publishXmlPath) && new FileInfo(publishXmlPath).Length > 0;
        if (exists)
        {
            try
            {
                document = XDocument.Load(publishXmlPath, LoadOptions.PreserveWhitespace);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "publish.xml 解析失败，请先修复该文件后再启动（未改动原文件）：" + ex.Message,
                    ex);
            }
        }
        else
        {
            document = new XDocument(
                new XDeclaration("1.0", "UTF-8", "yes"),
                new XElement("jsplugins"));
        }

        if (document.Root is null)
        {
            document.Add(new XElement("jsplugins"));
        }

        var root = document.Root!;
        if (!string.Equals(root.Name.LocalName, "jsplugins", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("publish.xml 根节点不是 jsplugins，未改动原文件。");
        }

        var ns = root.Name.Namespace;
        var matches = root.Elements()
            .Where(e => (e.Name.LocalName == "jsplugin" || e.Name.LocalName == "jspluginonline")
                        && string.Equals((string?)e.Attribute("name"), AddinName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var existingValid = matches.Count == 1
                            && matches[0].Name.LocalName == "jsplugin"
                            && TypesContainEt((string?)matches[0].Attribute("type"))
                            && string.Equals((string?)matches[0].Attribute("url"), PublishEntryUrl, StringComparison.OrdinalIgnoreCase)
                            && IsEnabled((string?)matches[0].Attribute("enable"));
        if (existingValid)
        {
            return false;
        }

        foreach (var match in matches)
        {
            match.Remove();
        }

        root.Add(new XElement(
            ns + "jsplugin",
            new XAttribute("name", AddinName),
            new XAttribute("type", "et"),
            new XAttribute("url", PublishEntryUrl),
            new XAttribute("enable", "enable_dev")));

        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = true,
            NewLineChars = "\r\n",
        };
        using (var writer = XmlWriter.Create(publishXmlPath, settings))
        {
            document.Save(writer);
        }

        return true;
    }

    private static bool TypesContainEt(string? type)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            return false;
        }

        return type.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(part => string.Equals(part, "et", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsEnabled(string? enable)
    {
        // 本地加载项通常使用 enable_dev；部分环境需要改为 true，均视为已启用，避免反复覆盖用户设置。
        return string.Equals(enable, "enable_dev", StringComparison.OrdinalIgnoreCase)
               || string.Equals(enable, "true", StringComparison.OrdinalIgnoreCase);
    }
}
