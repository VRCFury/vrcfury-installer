using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;

[InitializeOnLoad]
public class VRCFuryInstaller {

    private static readonly HttpClient HttpClient = new HttpClient();
    private const string StagedPackageKey = "VRCFuryInstaller.StagedPackage";

    static VRCFuryInstaller() {
        // A failing startup delayCall can discard the remaining callbacks for that frame.
        EditorApplication.update += Start;
    }

    private static async void Start() {
        EditorApplication.update -= Start;
        try {
            await InstallUnsafe();
        } catch (Exception e) {
            Debug.LogException(e);
            EditorUtility.DisplayDialog(
                "VRCFury Installer",
                "VRCFury encountered an error while installing." +
                " If the issue repeats, try re-downloading from https://vrcfury.com/download or ask on the" +
                " discord: https://vrcfury.com/discord\n\n" +
                e.Message + "\nCheck the unity console for details.",
                "Ok"
            );
        }
    }

    private static async Task<string> DownloadPackage() {
        var url = "https://vrcfury.com/downloadRawZip";
        Log("Downloading ...");
        var tempFile = FileUtil.GetUniqueTempPathInProject() + ".zip";
        try {
            using (var response = await HttpClient.GetAsync(url)) {
                response.EnsureSuccessStatusCode();
                using (var fs = new FileStream(tempFile, FileMode.CreateNew)) {
                    await response.Content.CopyToAsync(fs);
                }
            }
        } catch (Exception e) {
            throw new Exception($"Failed to download {url}\n{e.Message}", e);
        }

        Log("Extracting ...");
        var tmpDir = FileUtil.GetUniqueTempPathInProject();
        await Task.Run(() => ZipFile.ExtractToDirectory(tempFile, tmpDir));
        File.Delete(tempFile);
        return tmpDir;
    }

    private static async Task InstallUnsafe() {
        var tmpDir = SessionState.GetString(StagedPackageKey, "");
        SessionState.EraseString(StagedPackageKey);
        if (HasLocalDirectoryVrcfPackage()) {
            Log("Not running, because you have a vrcfury package installed in development mode (local directory)");
            return;
        }

        Log("Starting ...");
        if (tmpDir.Length == 0 || !File.Exists(Path.Combine(tmpDir, "package.json"))) {
            tmpDir = await DownloadPackage();
        }
        var json = File.ReadAllText(Path.Combine(tmpDir, "package.json"));
        var package = JsonUtility.FromJson<PackageManifest>(json);
        if (package?.name != "com.vrcfury.vrcfury" || string.IsNullOrWhiteSpace(package.version)) {
            throw new InvalidDataException("The downloaded archive does not contain a VRCFury package.");
        }

        if (HasLocalDirectoryVrcfPackage()) return;
        if (CleanManifest(true)) {
            // Removing the old package can reload the installer before the delay finishes.
            SessionState.SetString(StagedPackageKey, tmpDir);
            RefreshPackages();
            await Task.Delay(10000);
            SessionState.EraseString(StagedPackageKey);
        }

        var appRootDir = Path.GetDirectoryName(Application.dataPath);
        Directory.CreateDirectory(appRootDir + "/Temp/vrcfInstalling");

        CleanManifest(false);
        Delete(AssetDatabase.GUIDToAssetPath("00b990f230095454f82c345d433841ae"));
        Delete("Assets/VRCFury");
        Delete("Assets/VRCFury-installer");
        Delete("Packages/com.vrcfury.legacyprefabs.tgz");
        Delete("Packages/com.vrcfury.legacyprefabs");
        Delete("Packages/com.vrcfury.updater.tgz");
        Delete("Packages/com.vrcfury.updater");
        Delete("Packages/com.vrcfury.installer");
        Delete("Packages/com.vrcfury.vrcfury.tgz");
        Delete("Packages/com.vrcfury.vrcfury");

        Log($"Moving {tmpDir} to Packages/com.vrcfury.vrcfury");
        Directory.Move(tmpDir, "Packages/com.vrcfury.vrcfury");

        RefreshPackages();
    }

    private static void RefreshPackages() {
        Log("Triggering Package Resolve ...");
        Client.Resolve();
    }

    [Serializable]
    private class PackageManifest {
        public string name = "";
        public string version = "";
    }

    private const string ManifestPath = "Packages/manifest.json";

    // UPM dependencies are a flat map of strings. Keep the rest of the manifest verbatim.
    private const string JsonString = @"""(?:[^""\\]|\\.)*""";
    private static readonly Regex Dependencies = new Regex(
        @"""dependencies""\s*:\s*\{(?<body>(?:[^""{}]|" + JsonString + @")*)\}"
    );
    private static readonly Regex Dependency = new Regex(
        @"""(?<name>[^""]+)""\s*:\s*(?<value>" + JsonString + ")"
    );

    private static bool HasLocalDirectoryVrcfPackage() {
        if (!File.Exists(ManifestPath)) return false;
        var body = Dependencies.Match(File.ReadAllText(ManifestPath)).Groups["body"].Value;
        foreach (Match entry in Dependency.Matches(body)) {
            if (!entry.Groups["name"].Value.StartsWith("com.vrcfury.", StringComparison.Ordinal)) continue;
            var value = entry.Groups["value"].Value.Trim('"');
            if (value.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                && !value.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool CleanManifest(bool mainOnly) {
        if (!File.Exists(ManifestPath)) return false;
        var json = File.ReadAllText(ManifestPath);
        var body = Dependencies.Match(json).Groups["body"];
        var entries = Dependency.Matches(body.Value).Cast<Match>().ToArray();
        var keep = entries.Where(entry => {
            var name = entry.Groups["name"].Value;
            return mainOnly ? name != "com.vrcfury.vrcfury" : !name.StartsWith("com.vrcfury.", StringComparison.Ordinal);
        }).ToArray();
        if (entries.Length == keep.Length) return false;

        var indent = body.Value.Substring(0, entries.First().Index);
        var suffix = body.Value.Substring(entries.Last().Index + entries.Last().Length);
        var updated = indent + string.Join("," + indent, keep.Select(entry => entry.Value)) + suffix;
        var tempManifestPath = FileUtil.GetUniqueTempPathInProject();
        File.WriteAllText(tempManifestPath, json.Remove(body.Index, body.Length).Insert(body.Index, updated));
        File.Replace(tempManifestPath, ManifestPath, null);
        return true;
    }

    private static bool Delete(string path) {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (Directory.Exists(path)) {
            Log("Deleting directory: " + path);
            Directory.Delete(path, true);
            return true;
        }
        if (File.Exists(path)) {
            Log("Deleting file: " + path);
            File.Delete(path);
            return true;
        }

        return false;
    }

    private static void Log(string message) {
        Debug.Log($"VRCFury Installer > {message}");
    }
}
