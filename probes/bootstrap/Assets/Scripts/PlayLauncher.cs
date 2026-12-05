using System;
using UnityEngine;

namespace RWBootstrap
{
    // Lives on the Play scene's GameRoot. Attaches the game's components the way retail
    // level1 has them (measured with UnityPy): GameRoot {LatestVersionGetter, Root_Play},
    // Camera {BlackScreenFixer, ColorCorrectionCurves, CameraDriver}, Subcameras {SubcameraDriver},
    // ScreenFixerDummy {BlackScreenFixer}. Types are resolved by name: the game assemblies are
    // iOS-only plugins and BlackScreenFixer is internal.
    public class PlayLauncher : MonoBehaviour
    {
        static Type Game(string fullName)
        {
#if UNITY_IOS && !UNITY_EDITOR
            return typeof(Verse.Root_Play).Assembly.GetType(fullName)
                ?? typeof(UnityStandardAssets.ImageEffects.ColorCorrectionCurves).Assembly.GetType(fullName);
#else
            return null;
#endif
        }

        static Component Attach(string goName, string typeName)
        {
            try
            {
                var go = GameObject.Find(goName);
                var t = Game(typeName);
                if (go == null || t == null) { BootLog.Write("[PLAY][EXC] missing " + goName + "/" + typeName); return null; }
                var component = go.AddComponent(t);
                BootLog.Write("[PLAY] " + goName + " += " + typeName);
                return component;
            }
            catch (Exception e) { BootLog.Write("[PLAY][EXC] " + goName + " += " + typeName + ": " + e); return null; }
        }

        static void ConfigureCameraColor(Component component)
        {
            if (component == null) return;
            try
            {
                var type = component.GetType();
                foreach (string channel in new[] { "redChannel", "greenChannel", "blueChannel" })
                    type.GetField(channel).SetValue(component, AnimationCurve.Linear(0f, 0f, 1f, 1f));
                string[,] shaders = {
                    { "colorCorrectionCurvesShader", "Hidden/ColorCorrectionCurves" },
                    { "simpleColorCorrectionCurvesShader", "Hidden/ColorCorrectionCurvesSimple" },
                    { "colorCorrectionSelectiveShader", "Hidden/ColorCorrectionSelective" }
                };
                for (int i = 0; i < shaders.GetLength(0); i++)
                {
                    var shader = Resources.Load<Shader>("Materials/CameraEffects/" + shaders[i, 1]);
                    if (shader == null || !shader.isSupported)
                        throw new Exception("Camera color shader unavailable: " + shaders[i, 1]);
                    type.GetField(shaders[i, 0]).SetValue(component, shader);
                }
                BootLog.Write("[PLAY] camera color curves and three source shaders restored");
            }
            catch (Exception e) { BootLog.Write("[PLAY][EXC] camera color: " + e); }
        }

        void Awake()
        {
            BootLog.Write("[PLAY] PlayLauncher.Awake scene=" + gameObject.scene.name);
            // Camera first: CameraDriver.Awake looks up ReverbZoneDummy; Root_Play.Start
            // (next frame) reads CameraDriver/ColorCorrectionCurves/SubcameraDriver.
            Attach("Camera", "Verse.BlackScreenFixer");
            ConfigureCameraColor(Attach("Camera", "UnityStandardAssets.ImageEffects.ColorCorrectionCurves"));
            Attach("Camera", "Verse.CameraDriver");
            Attach("Subcameras", "Verse.SubcameraDriver");
            Attach("ScreenFixerDummy", "Verse.BlackScreenFixer");
            Attach("GameRoot", "RimWorld.LatestVersionGetter");
            Attach("GameRoot", "Verse.Root_Play");
        }
    }
}
