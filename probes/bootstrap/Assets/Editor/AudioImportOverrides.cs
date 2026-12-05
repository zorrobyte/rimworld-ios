using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

// Restore the owned clip settings, with lazy loading for gameplay audio on iOS.
public class AudioImportOverrides : AssetPostprocessor
{
    const string Root = "Assets/Resources/Sounds/";
    const float Quality = 0.7f;   // tunable; change then bump Version to re-import
    static Dictionary<string, string[]> spec;

    public override uint GetVersion() { return 3; }

    static void Load()
    {
        spec = new Dictionary<string, string[]>();
        const string p = "Assets/Editor/AudioImportSpec.tsv";
        if (!File.Exists(p)) return;
        foreach (var line in File.ReadAllLines(p))
        {
            var f = line.Split('\t');
            if (f.Length >= 4) spec[f[0].ToLowerInvariant()] = f;
        }
    }

    void OnPreprocessAudio()
    {
        if (!assetPath.StartsWith(Root)) return;
        if (spec == null) Load();
        string rel = assetPath.Substring(Root.Length);
        int dot = rel.LastIndexOf('.');
        if (dot > 0) rel = rel.Substring(0, dot);
        int load = 1; bool preload = true, bg = false;
        string[] f;
        if (spec.TryGetValue(rel.ToLowerInvariant(), out f))
        {
            load = int.Parse(f[1]); preload = f[2] == "1"; bg = f[3] == "1";
        }
        var imp = (AudioImporter)assetImporter;
        var s = new AudioImporterSampleSettings
        {
            loadType = load == 0 ? AudioClipLoadType.DecompressOnLoad
                     : load == 2 ? AudioClipLoadType.Streaming
                     : AudioClipLoadType.CompressedInMemory,
            compressionFormat = AudioCompressionFormat.Vorbis,
            sampleRateSetting = AudioSampleRateSetting.PreserveSampleRate,
            quality = Quality,
            preloadAudioData = preload,
        };
        imp.forceToMono = false;
        imp.loadInBackground = bg;
        imp.defaultSampleSettings = s;
        imp.SetOverrideSampleSettings("iOS", MobileSettings(rel, new FileInfo(assetPath).Length, s));
    }
    internal static AudioImporterSampleSettings MobileSettings(string path, long sourceBytes,
        AudioImporterSampleSettings settings)
    {
        if (settings.loadType == AudioClipLoadType.Streaming
            || path.StartsWith("UI/", System.StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("Songs/Entry/", System.StringComparison.OrdinalIgnoreCase))
            return settings;
        // Keep short one-shots cheap to mix. Long decoded ambience and loops
        // occupy more memory even after playback stops.
        if (settings.loadType == AudioClipLoadType.DecompressOnLoad && sourceBytes >= 1024 * 1024)
            settings.loadType = AudioClipLoadType.CompressedInMemory;
        settings.preloadAudioData = false;
        return settings;
    }
}
