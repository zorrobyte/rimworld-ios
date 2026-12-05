using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class BootstrapBuilder
{
    // Hand-recreated Entry scene (level0): GameRoot + Camera (+ light). Root_Entry and
    // LatestVersionGetter are attached by RWBootstrap.BootstrapLauncher at Awake because
    // the game assembly is an iOS-only plugin and invisible to the editor.
    static string MakeEntryScene()
    {
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        var root = new GameObject("GameRoot");
        root.AddComponent<RWBootstrap.BootstrapLauncher>();
        var camGo = new GameObject("Camera");
        camGo.tag = "MainCamera";
        var cam = camGo.AddComponent<Camera>();
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.1f, 0.1f, 0.12f);
        cam.orthographic = true;
        camGo.AddComponent<AudioListener>();
        var lg = new GameObject("Light");
        var l = lg.AddComponent<Light>();
        l.type = LightType.Directional;
        System.IO.Directory.CreateDirectory("Assets/Scenes");
        string path = "Assets/Scenes/Entry.unity";
        EditorSceneManager.SaveScene(scene, path);
        return path;
    }

    // Play scene (level1), recreated from retail values (UnityPy dump). PlayLauncher attaches
    // the game components at Awake. GenScene loads it by name "Play" for map gen / game load.
    static string MakePlayScene()
    {
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        var root = new GameObject("GameRoot");
        root.tag = "GameCoreDummy";
        root.transform.position = new Vector3(30f, 0f, 30f);
        root.AddComponent<RWBootstrap.PlayLauncher>();
        var camGo = new GameObject("Camera");
        camGo.tag = "CameraMap";
        camGo.transform.position = new Vector3(0f, 100f, 0f);
        camGo.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
        var cam = camGo.AddComponent<Camera>();
        cam.clearFlags = CameraClearFlags.Depth;
        cam.backgroundColor = new Color(0.1103f, 0.1087f, 0.1046f, 0.0196f);
        cam.orthographic = true;
        cam.orthographicSize = 15f;
        cam.nearClipPlane = 0.3f;
        cam.farClipPlane = 100f;
        cam.depth = 3f;
        cam.cullingMask = 4151;
        cam.allowHDR = false;
        cam.allowMSAA = true;
        camGo.AddComponent<AudioListener>();
        var sub = new GameObject("Subcameras");
        sub.transform.SetParent(camGo.transform, false);
        var rz = new GameObject("ReverbZoneDummy");
        rz.transform.position = new Vector3(88.196f, 0f, 22.185f);
        var zone = rz.AddComponent<AudioReverbZone>();
        zone.minDistance = 10f;
        zone.maxDistance = 45f;
        zone.reverbPreset = AudioReverbPreset.Generic;
        var fix = new GameObject("ScreenFixerDummy");
        fix.transform.position = new Vector3(106.348f, -494.73f, 275.606f);
        string path = "Assets/Scenes/Play.unity";
        EditorSceneManager.SaveScene(scene, path);
        return path;
    }

    public static void BuildIOS()
    {
        TextureImportOverrides.ApplySourceSettings();
        string scenePath = MakeEntryScene();
        string playPath = MakePlayScene();
        // A/B switch: RW_NO_SEEDS=1 builds without AotSeeds (does the legacy path need the seed file?)
        var defines = new System.Collections.Generic.List<string>();
        if (System.Environment.GetEnvironmentVariable("RW_NO_SEEDS") == "1") defines.Add("RW_NO_SEEDS");
        if (System.Environment.GetEnvironmentVariable("RW_AUTOTEST") == "1") defines.Add("RW_AUTOTEST");
        PlayerSettings.SetScriptingDefineSymbolsForGroup(BuildTargetGroup.iOS, string.Join(";", defines));
        PlayerSettings.productName = "RimWorld Mobile";
        PlayerSettings.applicationIdentifier = System.Environment.GetEnvironmentVariable("RW_BUNDLE_ID") ?? "local.rimworld.mobile";
        PlayerSettings.bundleVersion = "1.0";
        PlayerSettings.iOS.buildNumber = "24";
        PlayerSettings.companyName = "Personal build";
        PlayerSettings.SetScriptingBackend(BuildTargetGroup.iOS, ScriptingImplementation.IL2CPP);
        PlayerSettings.SetArchitecture(BuildTargetGroup.iOS, 1);
        PlayerSettings.SetIl2CppCodeGeneration(NamedBuildTarget.iOS, Il2CppCodeGeneration.OptimizeSpeed);
        PlayerSettings.SetIl2CppCompilerConfiguration(BuildTargetGroup.iOS, Il2CppCompilerConfiguration.Release);
        PlayerSettings.iOS.targetOSVersionString = "15.0";
        PlayerSettings.iOS.sdkVersion = System.Environment.GetEnvironmentVariable("RW_IOS_SIMULATOR") == "1"
            ? iOSSdkVersion.SimulatorSDK : iOSSdkVersion.DeviceSDK;
        PlayerSettings.iOS.appleDeveloperTeamID = System.Environment.GetEnvironmentVariable("RW_TEAM_ID") ?? "";
        PlayerSettings.iOS.appleEnableAutomaticSigning = true;
        PlayerSettings.iOS.targetDevice = iOSTargetDevice.iPhoneAndiPad;
        PlayerSettings.defaultInterfaceOrientation = UIOrientation.AutoRotation;
        PlayerSettings.allowedAutorotateToLandscapeLeft = true;
        PlayerSettings.allowedAutorotateToLandscapeRight = true;
        PlayerSettings.allowedAutorotateToPortrait = false;
        PlayerSettings.allowedAutorotateToPortraitUpsideDown = false;
        PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.iOS, false);
        PlayerSettings.SetGraphicsAPIs(BuildTarget.iOS, new[] { UnityEngine.Rendering.GraphicsDeviceType.Metal });
        PlayerSettings.stripEngineCode = false;
        PlayerSettings.SetManagedStrippingLevel(BuildTargetGroup.iOS, ManagedStrippingLevel.Minimal);
        PlayerSettings.gcIncremental = true;
        PlayerSettings.SetApiCompatibilityLevel(BuildTargetGroup.iOS, ApiCompatibilityLevel.NET_4_6);
        PlayerSettings.iOS.scriptCallOptimization = ScriptCallOptimizationLevel.SlowAndSafe;
        PlayerSettings.graphicsJobs = false;
        PlayerSettings.SplashScreen.show = true;
        PlayerSettings.SplashScreen.showUnityLogo = true;
        PlayerSettings.SetStackTraceLogType(LogType.Error, StackTraceLogType.ScriptOnly);
        PlayerSettings.SetStackTraceLogType(LogType.Exception, StackTraceLogType.ScriptOnly);
        PlayerSettings.SetStackTraceLogType(LogType.Warning, StackTraceLogType.ScriptOnly);
        PlayerSettings.SetStackTraceLogType(LogType.Log, StackTraceLogType.None);

        var opts = new BuildPlayerOptions
        {
            scenes = new[] { scenePath, playPath },
            locationPathName = System.Environment.GetEnvironmentVariable("RW_BUILD_PATH") ?? "build/ios",
            target = BuildTarget.iOS,
            options = BuildOptions.None
        };
        BuildReport rep = BuildPipeline.BuildPlayer(opts);
        Debug.Log("BUILD RESULT: " + rep.summary.result + " errors=" + rep.summary.totalErrors);
        if (rep.summary.result != BuildResult.Succeeded || rep.summary.totalErrors != 0)
            throw new System.Exception("Build failed: " + rep.summary.result + ", errors=" + rep.summary.totalErrors);
    }
}
