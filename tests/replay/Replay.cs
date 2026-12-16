// The CAD boundary ends at ExportCompletion. All publication calls use the built add-in.
using System;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using SolidWorksAssetExporter.AddIn;
using SolidWorksAssetExporter.Core;

internal static class Replay
{
    private static string Local(string port)
    {
        return "http://127.0.0.1:" + UInt16.Parse(port);
    }

    public static void Main(string[] args)
    {
        var root = Path.GetFullPath(args[0]);
        var settings = new ExporterSettings {
            AssetLibraryRoot = Path.Combine(root, "assets"),
            ProjectExportRoot = Path.Combine(root, "assembly_package"),
            ExportProject = true, UploadAfterExport = true, NotifyAssemblyParser = true,
            WanxiangBaseUrl = Local(args[1]), WanxiangApiKey = "local-replay",
            AssemblyParserBaseUrl = Local(args[2]), AssemblyParserProviderToken = "isolated-provider",
            AssemblyParserProjectCode = "TLC-AUTO-01", SaveRegistryLocally = false
        };
        var path = Directory.GetFiles(settings.ProjectExportRoot, "export-report.json", SearchOption.AllDirectories).Single();
        var report = JsonFile.Read<ExportReport>(path);
        var export = new ExportCompletion { ProjectDirectory = Path.GetDirectoryName(path) };
        var refs = report.CreatedAssets.Concat(report.ReusedAssets).Distinct().OrderBy(id => id).ToArray();
        foreach (var id in refs)
        {
            if (id == args[3]) continue;
            var pair = id.Split(':');
            var uuid = Guid.ParseExact(pair[0], "D").ToString("D");
            var version = int.Parse(pair[1]);
            var dir = Path.Combine(settings.AssetLibraryRoot, uuid, "v" + version);
            var manifest = JsonFile.Read<AssetManifest>(Path.Combine(dir, "asset_" + uuid + "_v" + version + ".json"));
            if (manifest.Uuid != uuid || manifest.Version != version)
                throw new InvalidDataException("Wrong asset version in snapshot");
            export.AssetDirectories.Add(dir);
            export.AssetRegistrations.Add(new AssetRegistration {
                AssetId = id, Uuid = uuid, Version = version, ContentFingerprint = manifest.ContentFingerprint,
                Name = manifest.Properties["零件名"].Trim()
            });
        }
        var result = new WanxiangExportUploader().Upload(export, settings);
        var check = result.AssemblyPreflight;
        Console.WriteLine(new JavaScriptSerializer().Serialize(new {
            created = result.AssetVersionsRegistered, reused = result.AssetVersionsAlreadyRegistered,
            archive = result.RemoteProjectDirectory, job = result.AssemblyParseJobId,
            verdict = check == null ? null : check.Verdict, error = check == null ? null : check.ErrorCode,
            failure = result.AssemblyPreflightError ?? result.AssemblyParseError
        }));
    }
}
