using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;

// Restore sampling, color space and mipmap settings from the owned game.
// Keep source dimensions, use ASTC for mobile textures and uncompressed
// pixels for small UI graphics. Generated TextureImportSpec.tsv stays local.

public class TextureImportOverrides : AssetPostprocessor
{
    static Dictionary<string, string[]> sourceSettings;

    public override uint GetVersion() { return 3; }

    static void LoadSourceSettings()
    {
        sourceSettings = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        const string path = "Assets/Editor/TextureImportSpec.tsv";
        if (!File.Exists(path)) return;
        foreach (var line in File.ReadAllLines(path))
        {
            var columns = line.Split('\t');
            if (columns.Length == 10) sourceSettings[columns[0]] = columns;
        }
    }

    static readonly string[] ReadableHints =
    {
        "PlaceholderImage_Gear", "PlaceholderImage",
        "UI/Cursors/CursorCustom",
        "DestroyUnnaturalCorpse", "ShamblerScarOverlay", "NerveSpiker",
        "LiberationSans SDF - Fallback",
    };

    void OnPreprocessTexture()
    {
        if (!assetPath.StartsWith("Assets/Resources/Textures/", StringComparison.OrdinalIgnoreCase))
            return;
        Configure((TextureImporter)assetImporter, assetPath.Substring("Assets/Resources/Textures/".Length));
    }

    // A TSV update does not trigger OnPreprocessTexture for unchanged PNGs.
    // Reconcile existing importers before exporting, including cached assets.
    public static void ApplySourceSettings()
    {
        LoadSourceSettings();
        int updated = 0;
        foreach (var entry in sourceSettings)
        {
            string path = "Assets/Resources/Textures/" + entry.Key;
            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (importer == null) throw new Exception("Missing owned texture: " + path);
            string before = EditorJsonUtility.ToJson(importer);
            Configure(importer, entry.Key);
            if (before == EditorJsonUtility.ToJson(importer)) continue;
            importer.SaveAndReimport();
            updated++;
        }
        Debug.Log("OWNED TEXTURE SETTINGS: checked=" + sourceSettings.Count + " updated=" + updated);
    }

    static void Configure(TextureImporter importer, string rel)
    {
        if (sourceSettings == null) LoadSourceSettings();
        int width = 1024, height = 1024;
        string[] original;
        if (sourceSettings.TryGetValue(rel, out original))
        {
            importer.sRGBTexture = original[1] == "1";
            importer.filterMode = (FilterMode)int.Parse(original[2]);
            importer.wrapModeU = (TextureWrapMode)int.Parse(original[3]);
            importer.wrapModeV = (TextureWrapMode)int.Parse(original[4]);
            importer.anisoLevel = int.Parse(original[5]);
            importer.mipmapEnabled = original[6] == "1";
            importer.isReadable = original[7] == "1";
            width = int.Parse(original[8]); height = int.Parse(original[9]);
        }
        importer.npotScale = TextureImporterNPOTScale.None;
        bool isHeroArt = rel.StartsWith("UI/HeroArt/", StringComparison.OrdinalIgnoreCase);
        bool exactPixels = (IsTinyUIPath(rel) && Mathf.Max(width, height) <= 128)
            || rel.Equals("Things/Gas/GasCloudThickA.png", StringComparison.OrdinalIgnoreCase)
            || rel.Equals("Other/FogOfWarDetail.png", StringComparison.OrdinalIgnoreCase);

        var settings = new TextureImporterPlatformSettings
        {
            name = "iPhone",
            overridden = true,
            resizeAlgorithm = TextureResizeAlgorithm.Mitchell,
        };
        if (isHeroArt)
        {
            settings.format = TextureImporterFormat.ASTC_4x4;
        }
        else if (exactPixels)
        {
            settings.format = TextureImporterFormat.RGBA32;
        }
        else
        {
            settings.format = TextureImporterFormat.ASTC_6x6;
        }
        settings.maxTextureSize = Mathf.Clamp(Mathf.NextPowerOfTwo(Mathf.Max(width, height)), 32, 8192);
        settings.textureCompression = exactPixels ? TextureImporterCompression.Uncompressed : TextureImporterCompression.Compressed;
        settings.compressionQuality = 50;
        importer.SetPlatformTextureSettings(settings);

        foreach (string hint in ReadableHints)
        {
            if (rel.Contains(hint))
            {
                importer.isReadable = true;
                break;
            }
        }
    }

    static readonly string[] TinyRoots =
    {
        "UI/Widgets/", "UI/Buttons/", "UI/Icons/", "UI/Cursors/",
        "UI/Commands/", "UI/Abilities/", "UI/CodexEntries/",
        "UI/Overlays/", "UI/Misc/", "UI/Developer/",
        "UI/Paths/", "UI/Designators/",
        "Designations/", "Damage/", "Other/",
        "Things/Mote/SpeechSymbols/", "Things/Mote/",
    };

    static bool IsTinyUIPath(string rel)
    {
        foreach (string root in TinyRoots)
        {
            if (rel.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
