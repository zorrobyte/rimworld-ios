using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

// Draw two differently colored instances in one batch, then read actual GPU pixels.
public static class InstancedShaderVerify
{
    public static void Run()
    {
        var shader = Resources.Load<Shader>("Materials/Map/Mote");
        if (shader == null || !shader.isSupported)
            throw new Exception("Owned Mote shader is unavailable");
        if (!SystemInfo.supportsInstancing)
            throw new Exception("The active graphics device does not support instancing");
        var mesh = new Mesh { name = "Instancing verification quad" };
        mesh.vertices = new[] {
            new Vector3(-0.4f, -0.4f, 0), new Vector3(-0.4f, 0.4f, 0),
            new Vector3(0.4f, 0.4f, 0), new Vector3(0.4f, -0.4f, 0) };
        mesh.uv = new[] { Vector2.zero, Vector2.up, Vector2.one, Vector2.right };
        mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
        var material = new Material(shader) { enableInstancing = true };
        material.SetTexture("_MainTex", Texture2D.whiteTexture);
        material.SetColor("_Color", Color.green);
        material.SetColor("_Color2", Color.white);
        var target = new RenderTexture(128, 64, 24, RenderTextureFormat.ARGB32,
            RenderTextureReadWrite.Linear);
        var pixels = new Texture2D(128, 64, TextureFormat.RGBA32, false, true);
        var owner = new GameObject("Instancing verification camera") { hideFlags = HideFlags.HideAndDontSave };
        var camera = owner.AddComponent<Camera>();
        camera.enabled = false;
        camera.transform.position = new Vector3(0, 0, -10);
        camera.orthographic = true;
        camera.orthographicSize = 0.6f;
        camera.aspect = 2;
        camera.cullingMask = 0;
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = Color.clear;
        camera.allowHDR = false;
        camera.allowMSAA = false;
        camera.targetTexture = target;
        var previous = RenderTexture.active;
        try
        {
            Verify(camera, mesh, material, pixels, true);
            Verify(camera, mesh, material, pixels, false);
            Debug.Log("INSTANCED SHADER PROBE PASSED: two colors, distinct alpha and material fallback");
            VerifyGasAndFog(camera, mesh, pixels);
        }
        finally
        {
            RenderTexture.active = previous;
            camera.targetTexture = null;
            Object.DestroyImmediate(owner);
            Object.DestroyImmediate(pixels);
            target.Release();
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(material);
            Object.DestroyImmediate(mesh);
        }
    }

    static void VerifyGasAndFog(Camera camera, Mesh mesh, Texture2D pixels)
    {
        var gas = Resources.Load<Shader>("Materials/Map/GasRotating");
        var fog = Resources.Load<Shader>("Materials/Misc/FogOfWar");
        if (gas == null || fog == null || !gas.isSupported || !fog.isSupported)
            throw new Exception("Owned gas or fog shader is unavailable");

        var gasMaterial = new Material(gas);
        var fogMaterial = new Material(fog);
        try
        {
            gasMaterial.SetTexture("_MainTex", Texture2D.whiteTexture);
            gasMaterial.SetTexture("_ToxGasTex", Texture2D.whiteTexture);
            fogMaterial.SetTexture("_MainTex", Texture2D.whiteTexture);
            fogMaterial.SetTexture("_DetailTex", Texture2D.whiteTexture);
            var toxin = new Color(0f, 1f, 0f, 0f);
            mesh.colors = new[] { toxin, toxin, toxin, toxin };
            Color sample = SampleEffect(camera, mesh, gasMaterial, pixels, 64);
            if (sample.g < .10f || sample.g <= sample.r || sample.r < sample.b * 3f)
                throw new Exception("Gas toxin channel did not produce the expected tint: " + sample);

            var transparent = new Color(1f, 1f, 1f, 0f);
            mesh.colors = new[] { transparent, transparent, Color.white, Color.white };
            Color fogLow = SampleEffect(camera, mesh, fogMaterial, pixels, 53);
            Color fogHigh = pixels.GetPixel(75, 32);
            if (fogLow.r < .10f || fogLow.r >= .45f || fogHigh.r <= .55f || fogHigh.r > .95f)
                throw new Exception($"Fog edge did not interpolate vertex alpha: {fogLow} / {fogHigh}");
            Debug.Log($"EFFECT SHADER PROBE PASSED: gas toxin={sample}, fog edge={fogLow.r:F3}/{fogHigh.r:F3}");
        }
        finally
        {
            Object.DestroyImmediate(gasMaterial);
            Object.DestroyImmediate(fogMaterial);
        }
    }

    static Color SampleEffect(Camera camera, Mesh mesh, Material material, Texture2D pixels, int x)
    {
        using (var commands = new CommandBuffer { name = "Verify gas and fog shaders" })
        {
            commands.DrawMesh(mesh, Matrix4x4.identity, material, 0, 0);
            camera.AddCommandBuffer(CameraEvent.AfterForwardOpaque, commands);
            try
            {
                camera.Render();
                RenderTexture.active = camera.targetTexture;
                pixels.ReadPixels(new Rect(0, 0, 128, 64), 0, 0);
                pixels.Apply();
                return pixels.GetPixel(x, 32);
            }
            finally { camera.RemoveCommandBuffer(CameraEvent.AfterForwardOpaque, commands); }
        }
    }

    static void Verify(Camera camera, Mesh mesh, Material material, Texture2D pixels, bool secondArray)
    {
        var properties = new MaterialPropertyBlock();
        properties.SetVectorArray("_Color", new[] {
            new Vector4(1, 0, 0, 1), new Vector4(0, 0, 1, secondArray ? 1 : 0.25f) });
        if (secondArray)
            properties.SetVectorArray("_Color2", new[] { Vector4.one, new Vector4(1, 1, 1, 0.25f) });
        var matrices = new[] {
            Matrix4x4.Translate(new Vector3(-0.6f, 0, 0)),
            Matrix4x4.Translate(new Vector3(0.6f, 0, 0)) };
        using (var commands = new CommandBuffer { name = "Verify owned shader instance properties" })
        {
            commands.DrawMeshInstanced(mesh, 0, material, 0, matrices, 2, properties);
            camera.AddCommandBuffer(CameraEvent.AfterForwardOpaque, commands);
            try
            {
                camera.Render();
                RenderTexture.active = camera.targetTexture;
                pixels.ReadPixels(new Rect(0, 0, 128, 64), 0, 0);
                pixels.Apply();
                Color left = pixels.GetPixel(32, 32), right = pixels.GetPixel(96, 32);
                string label = secondArray ? "two property arrays" : "material Color2 fallback";
                Debug.Log("INSTANCED SHADER PROBE " + label + ": left=" + left + " right=" + right);
                if (Mathf.Abs(left.r - 1) > 0.05f || left.g > 0.05f || left.b > 0.05f
                    || right.r > 0.05f || right.g > 0.05f || Mathf.Abs(right.b - 0.25f) > 0.05f)
                    throw new Exception("Per-instance color/alpha failed: " + label);
            }
            finally { camera.RemoveCommandBuffer(CameraEvent.AfterForwardOpaque, commands); }
        }
    }
}
