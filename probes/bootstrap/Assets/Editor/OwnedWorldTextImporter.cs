using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

public static class OwnedWorldTextImporter
{
    [Serializable] class Manifest { public int prefab; public Record[] records; }
    [Serializable] class FloatProperty { public string name; public float value; }
    [Serializable] class ColorProperty { public string name; public float[] value; }
    [Serializable] class TextureProperty { public string name; public int id; public float[] scale, offset; }
    [Serializable] class Binding { public string path; public int id; }
    [Serializable] class Record
    {
        public int id, shader, queue, layer, filter, wrapU, wrapV;
        public string kind, name, path, className, json;
        public bool active, srgb, readable;
        public int[] refs, components;
        public string[] keywords;
        public FloatProperty[] floats;
        public ColorProperty[] colors;
        public TextureProperty[] textures;
        public Binding[] bindings;
    }

    static Type Resolve(string name)
    {
        var type = typeof(OwnedWorldTextImporter).Assembly.GetType(name);
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            if (type == null) type = assembly.GetType(name);
        return type ?? throw new Exception("WorldText component type unavailable: " + name);
    }

    public static void Run()
    {
        string path = Environment.GetEnvironmentVariable("RW_WORLD_TEXT_MANIFEST");
        if (string.IsNullOrEmpty(path)) throw new Exception("Set RW_WORLD_TEXT_MANIFEST to world-text-import.json");
        var manifest = JsonUtility.FromJson<Manifest>(File.ReadAllText(path));
        var assets = new Dictionary<int, Object> { [0] = null };
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        GameObject root = null;
        try
        {
            foreach (var record in manifest.records)
            {
                if (!string.IsNullOrEmpty(record.path)) Directory.CreateDirectory(Path.GetDirectoryName(record.path));
                if (record.kind == "Texture2D")
                {
                    var importer = (TextureImporter)AssetImporter.GetAtPath(record.path);
                    importer.textureType = TextureImporterType.Default;
                    importer.sRGBTexture = record.srgb;
                    importer.isReadable = record.readable;
                    importer.mipmapEnabled = false;
                    importer.alphaIsTransparency = false;
                    importer.npotScale = TextureImporterNPOTScale.None;
                    importer.filterMode = (FilterMode)record.filter;
                    importer.wrapModeU = (TextureWrapMode)record.wrapU;
                    importer.wrapModeV = (TextureWrapMode)record.wrapV;
                    importer.textureCompression = TextureImporterCompression.Uncompressed;
                    importer.SetPlatformTextureSettings(new TextureImporterPlatformSettings {
                        name = "iPhone", overridden = true, format = TextureImporterFormat.RGBA32,
                        maxTextureSize = 2048, textureCompression = TextureImporterCompression.Uncompressed });
                    importer.SaveAndReimport();
                }
                if (record.kind == "Shader" || record.kind == "Texture2D" || record.kind == "TextAsset")
                    assets[record.id] = AssetDatabase.LoadMainAssetAtPath(record.path)
                        ?? throw new Exception("Missing WorldText asset: " + record.path);
                else if (record.kind == "MonoBehaviour" && record.className != "TMPro.TextMeshPro")
                {
                    var existing = AssetDatabase.LoadMainAssetAtPath(record.path);
                    if (existing == null)
                    {
                        existing = ScriptableObject.CreateInstance(Resolve(record.className));
                        AssetDatabase.CreateAsset(existing, record.path);
                    }
                    assets[record.id] = existing;
                }
                else if (record.kind == "GameObject")
                {
                    root = new GameObject(record.name, typeof(RectTransform));
                    root.SetActive(false);
                    root.layer = record.layer;
                    assets[record.id] = root;
                }
            }
            if (root == null) throw new Exception("WorldText prefab is missing");
            foreach (var record in manifest.records)
            {
                if (record.kind == "RectTransform") assets[record.id] = root.GetComponent<RectTransform>();
                else if (record.kind == "MeshRenderer") assets[record.id] = root.AddComponent<MeshRenderer>();
                else if (record.className == "TMPro.TextMeshPro") assets[record.id] = root.AddComponent(Resolve(record.className));
            }
            foreach (var record in manifest.records)
            {
                if (record.kind != "Material") continue;
                var material = AssetDatabase.LoadAssetAtPath<Material>(record.path);
                if (material == null)
                {
                    material = new Material((Shader)assets[record.shader]);
                    AssetDatabase.CreateAsset(material, record.path);
                }
                material.shader = (Shader)assets[record.shader];
                material.name = record.name;
                material.shaderKeywords = record.keywords;
                material.renderQueue = record.queue;
                foreach (var property in record.floats) material.SetFloat(property.name, property.value);
                foreach (var property in record.colors) material.SetColor(property.name, new Color(property.value[0], property.value[1], property.value[2], property.value[3]));
                // Bind after all materials exist; texture/shader records are already imported.
                foreach (var property in record.textures)
                {
                    material.SetTexture(property.name, (Texture)assets[property.id]);
                    material.SetTextureScale(property.name, new Vector2(property.scale[0], property.scale[1]));
                    material.SetTextureOffset(property.name, new Vector2(property.offset[0], property.offset[1]));
                }
                assets[record.id] = material;
                EditorUtility.SetDirty(material);
            }
            foreach (var record in manifest.records)
            {
                if (string.IsNullOrEmpty(record.json)) continue;
                string json = Regex.Replace(record.json, "\"__RW_OBJECT_\\d+__\"", "{\"fileID\":0}");
                string shape = EditorJsonUtility.ToJson(assets[record.id]);
                var wrapper = Regex.Match(shape, "^\\s*\\{\\s*\"([^\"]+)\"\\s*:\\s*\\{");
                if (wrapper.Success) json = "{\"" + wrapper.Groups[1].Value + "\":" + json + "}";
                EditorJsonUtility.FromJsonOverwrite(json, assets[record.id]);
                var serialized = new SerializedObject(assets[record.id]);
                foreach (var binding in record.bindings)
                {
                    var property = serialized.FindProperty(binding.path);
                    if (property == null || property.propertyType != SerializedPropertyType.ObjectReference)
                        throw new Exception("WorldText reference property not found: " + record.id + "/" + binding.path);
                    property.objectReferenceValue = assets[binding.id];
                }
                serialized.ApplyModifiedPropertiesWithoutUndo();
                EditorUtility.SetDirty(assets[record.id]);
            }
            foreach (var record in manifest.records)
            {
                if (record.className == "TMPro.TMP_FontAsset")
                {
                    var glyphs = (System.Collections.ICollection)assets[record.id].GetType().GetProperty("glyphTable").GetValue(assets[record.id]);
                    if (glyphs == null || glyphs.Count == 0) throw new Exception("WorldText font glyph table not restored: " + record.id);
                    Debug.Log("WORLD TEXT GLYPHS " + record.id + " count=" + glyphs.Count);
                }
                if (record.className == "TMPro.TextMeshPro"
                    && assets[record.id].GetType().GetProperty("font").GetValue(assets[record.id]) == null)
                    throw new Exception("WorldText prefab font reference not restored");
            }
            AssetDatabase.SaveAssets();
            foreach (var record in manifest.records)
                if (record.id == manifest.prefab)
                {
                    root.SetActive(record.active);
                    PrefabUtility.SaveAsPrefabAsset(root, record.path);
                }
            AssetDatabase.SaveAssets();
            Debug.Log("OWNED WORLD TEXT IMPORT: " + manifest.records.Length + " source objects restored");
        }
        finally { if (root != null) Object.DestroyImmediate(root); }
    }
}
