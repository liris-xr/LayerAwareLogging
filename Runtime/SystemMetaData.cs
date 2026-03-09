using System;
using System.Globalization;
using System.IO;
using UnityEngine;

[DisallowMultipleComponent]
public class SystemMetaData : MonoBehaviour
{
    [Header("Output")]
    public bool writeToFile = true;
    public bool logToConsole = true;
    public string outputFileName = "system_metadata.json"; 

    [Header("Packages to probe (manifest.json)")]
    public string[] packageNames = new string[]
    {
        "com.unity.xr.management",
        "com.unity.xr.openxr",
        "com.meta.xr.sdk.core",
        "com.meta.xr.sdk.interaction.ovr",
        "com.meta.xr.sdk.movement"
    };

    [Serializable]
    class PackageVersion { public string package; public string version; }

    [Serializable]
    class MetaVersions
    {
        public string unityVersion;
        public string platform;
        public string timestampUtcIso;
        public PackageVersion[] packages;
        // Added Android software version field (best-effort)
        public string androidSoftwareVersion;
    }

    void Start()
    {
        try
        {
            var meta = BuildMetadata();
            string json = JsonUtility.ToJson(meta, true);

            if (logToConsole) Debug.Log("[MetaDataLogger]\n" + json);

            if (writeToFile)
            {
                string ts = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                string filename = string.IsNullOrEmpty(outputFileName) ? $"meta_versions_{ts}.json" : outputFileName;
                string path = Path.Combine(Application.persistentDataPath, filename);
                File.WriteAllText(path, json, System.Text.Encoding.UTF8);
                Debug.Log($"[MetaDataLogger] Wrote metadata JSON to: {path}");
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[MetaDataLogger] Failed to collect/write metadata: " + e.Message);
        }
    }

    MetaVersions BuildMetadata()
    {
        var mv = new MetaVersions
        {
            unityVersion = Application.unityVersion,
            platform = Application.platform.ToString(),
            timestampUtcIso = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            packages = new PackageVersion[packageNames.Length],
            androidSoftwareVersion = ProbeAndroidSoftwareVersion()
        };

        for (int i = 0; i < packageNames.Length; ++i)
        {
            string pkg = packageNames[i];
            string ver = ProbeManifestForPackageVersion(pkg);
            mv.packages[i] = new PackageVersion { package = pkg, version = ver };
        }

        return mv;
    }

    // Minimal, best-effort: read Packages/manifest.json and extract the version string for the packageName key.
    // Returns "NA" when unavailable.
    private static string ProbeManifestForPackageVersion(string packageName)
    {
        try
        {
            string manifestPath = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Packages", "manifest.json"));
            if (!File.Exists(manifestPath)) return "NA";
            string txt = File.ReadAllText(manifestPath);
            int idx = txt.IndexOf($"\"{packageName}\"", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return "NA";
            int colon = txt.IndexOf(':', idx);
            if (colon < 0) return "NA";
            int firstQuote = txt.IndexOf('"', colon + 1);
            if (firstQuote < 0) return "NA";
            int secondQuote = txt.IndexOf('"', firstQuote + 1);
            if (secondQuote <= firstQuote) return "NA";
            return txt.Substring(firstQuote + 1, secondQuote - firstQuote - 1);
        }
        catch { return "NA"; }
    }

    // Best-effort probe of Android software version (RELEASE and SDK_INT).
    // Returns "NA" on non-Android platforms or when the information cannot be obtained.
    private static string ProbeAndroidSoftwareVersion()
    {
        try
        {
            if (Application.platform != RuntimePlatform.Android) return "NA";

            // Use AndroidJavaClass to read android.os.Build.VERSION fields
            using (var verClass = new AndroidJavaClass("android.os.Build$VERSION"))
            {
                string release = "NA";
                int sdk = -1;

                try
                {
                    release = verClass.GetStatic<string>("RELEASE") ?? "NA";
                }
                catch { release = "NA"; }

                try
                {
                    // SDK_INT is an integer
                    sdk = verClass.GetStatic<int>("SDK_INT");
                }
                catch { sdk = -1; }

                if (sdk >= 0)
                    return $"{release} (SDK {sdk})";
                return release;
            }
        }
        catch
        {
            return "NA";
        }
    }
}
