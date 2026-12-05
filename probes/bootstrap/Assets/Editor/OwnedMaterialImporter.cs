using System;
using System.IO;
using UnityEditor;
using UnityEngine;

public static class OwnedMaterialImporter
{
    [Serializable] public class Manifest { public MaterialRecord[] materials; }
    [Serializable] public class NumberProperty { public string name; public float value; }
    [Serializable] public class ColorProperty { public string name; public float[] value; }
    [Serializable] public class TextureProperty { public string name; public string asset; public float[] scale; public float[] offset; }
    [Serializable] public class MaterialRecord
    {
        public string name, path, shader;
        public int queue;
        public bool instancing;
        public string[] keywords;
        public NumberProperty[] floats;
        public ColorProperty[] colors;
        public TextureProperty[] textures;
    }

    public static void Run()
    {
        var manifestPath = Environment.GetEnvironmentVariable("RW_MATERIAL_MANIFEST");
        if (string.IsNullOrEmpty(manifestPath)) throw new Exception("Set RW_MATERIAL_MANIFEST to the local material-import.json");
        var manifest = JsonUtility.FromJson<Manifest>(File.ReadAllText(manifestPath));
        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
        int errors = 0;
        foreach (var record in manifest.materials)
        {
            var shader = record.shader.StartsWith("builtin:")
                ? Shader.Find(record.shader.Substring("builtin:".Length))
                : AssetDatabase.LoadAssetAtPath<Shader>(record.shader);
            if (shader == null) { Debug.LogError("Missing shader: " + record.shader); errors++; continue; }
            foreach (var message in ShaderUtil.GetShaderMessages(shader))
                if (message.severity.ToString() == "Error") { Debug.LogError(record.shader + ": " + message.message); errors++; }
            var material = new Material(shader) { name = record.name, renderQueue = record.queue, enableInstancing = record.instancing };
            material.shaderKeywords = record.keywords;
            foreach (var property in record.floats) material.SetFloat(property.name, property.value);
            foreach (var property in record.colors) material.SetColor(property.name, new Color(property.value[0], property.value[1], property.value[2], property.value[3]));
            foreach (var property in record.textures)
            {
                if (!string.IsNullOrEmpty(property.asset))
                {
                    var texture = AssetDatabase.LoadAssetAtPath<Texture>(property.asset);
                    if (texture == null) { Debug.LogError("Missing material texture: " + property.asset); errors++; }
                    material.SetTexture(property.name, texture);
                }
                material.SetTextureScale(property.name, new Vector2(property.scale[0], property.scale[1]));
                material.SetTextureOffset(property.name, new Vector2(property.offset[0], property.offset[1]));
            }
            Directory.CreateDirectory(Path.GetDirectoryName(record.path));
            var existing = AssetDatabase.LoadAssetAtPath<Material>(record.path);
            if (existing == null) AssetDatabase.CreateAsset(material, record.path);
            else { EditorUtility.CopySerialized(material, existing); UnityEngine.Object.DestroyImmediate(material); }
        }
        AssetDatabase.SaveAssets();
        Debug.Log("OWNED MATERIAL IMPORT: " + manifest.materials.Length + " materials, " + errors + " errors");
        EditorApplication.Exit(errors == 0 ? 0 : 2);
    }
}
