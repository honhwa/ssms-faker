// Builds the extension and packs it as a .vsix. The VS SDK's packager only runs on Windows; this one runs anywhere.
// Run it from the repository root: dotnet run --project tools/PackVsix
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

var root = Directory.GetCurrentDirectory();
var project = Path.Combine(root, "src", "SsmsFakeData");
if (!Directory.Exists(project)) { Console.Error.WriteLine("Run this from the repository root."); return 1; }

var build = Process.Start(new ProcessStartInfo("dotnet", ["build", project, "-c", "Release", "-v", "quiet", "-nologo"]))!;
build.WaitForExit();
if (build.ExitCode != 0) return build.ExitCode;

// Only these files ship. Everything else in the output folder belongs to SSMS.
string[] names = ["extension.vsixmanifest", "SsmsFakeData.pkgdef", "SsmsFakeData.dll", "SsmsFakeData.UI.dll", "SsmsFakeData.Core.dll", "Bogus.dll"];
var output = Path.Combine(project, "bin", "Release", "net48");
var files = names.Select(n => new FileInfo(Path.Combine(output, n))).ToList();
if (files.FirstOrDefault(f => !f.Exists) is { } missing) { Console.Error.WriteLine("Missing " + missing.FullName); return 1; }

var manifest = XDocument.Load(files[0].FullName);
XNamespace ns = "http://schemas.microsoft.com/developer/vsx-schema/2011";
var identity = manifest.Descendants(ns + "Identity").Single();
string id = (string)identity.Attribute("Id")!, version = (string)identity.Attribute("Version")!;
var dependencies = manifest.Descendants(ns + "Prerequisite").ToDictionary(p => (string)p.Attribute("Id")!, p => (string)p.Attribute("Version")!);
var size = files.Sum(f => f.Length);
var folder = @"[installdir]\Common7\IDE\Extensions\SsmsFakeData";
var fileName = $"SsmsFakeData-{version}.vsix";

var packageJson = JsonSerializer.Serialize(new
{
    id, version, type = "Vsix", vsixId = id, extensionDir = folder,
    files = names.Select(n => new { fileName = "/" + n, sha256 = (string?)null }),
    installSizes = new { targetDrive = size }, dependencies
});
var catalogJson = JsonSerializer.Serialize(new
{
    manifestVersion = "1.1",
    info = new { id = $"{id},version={version}", manifestType = "Extension" },
    packages = new object[]
    {
        new
        {
            id = "Component." + id, version, type = "Component", extension = true,
            dependencies = new Dictionary<string, string>(dependencies) { [id] = version },
            localizedResources = new[] { new { language = "en-US", title = (string)manifest.Descendants(ns + "DisplayName").Single(), description = (string)manifest.Descendants(ns + "Description").Single() } }
        },
        new { id, version, type = "Vsix", payloads = new[] { new { fileName, size } }, vsixId = id, extensionDir = folder, installSizes = new { targetDrive = size } }
    }
});
const string types = """<?xml version="1.0" encoding="utf-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="vsixmanifest" ContentType="text/xml" /><Default Extension="dll" ContentType="application/octet-stream" /><Default Extension="pkgdef" ContentType="text/plain" /><Default Extension="json" ContentType="application/json" /></Types>""";

var target = Path.Combine(root, "dist", fileName);
Directory.CreateDirectory(Path.GetDirectoryName(target)!);
File.Delete(target);
using (var zip = ZipFile.Open(target, ZipArchiveMode.Create))
{
    foreach (var f in files) zip.CreateEntryFromFile(f.FullName, f.Name, CompressionLevel.Optimal);
    foreach (var (name, text) in new[] { ("manifest.json", packageJson), ("catalog.json", catalogJson), ("[Content_Types].xml", types) })
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(text);
    }
}
Console.WriteLine($"{target} ({new FileInfo(target).Length / 1024:N0} KB)");
return 0;
