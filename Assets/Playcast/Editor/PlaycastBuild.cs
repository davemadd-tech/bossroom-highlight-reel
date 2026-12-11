// Command-line builds for the Playcast Boss Room highlight reel.
//   Unity -batchmode -quit -projectPath . -buildTarget Android -executeMethod Playcast.Editor.PlaycastBuild.BuildAndroid
//   Unity -batchmode -quit -projectPath . -buildTarget StandaloneLinux64 -executeMethod Playcast.Editor.PlaycastBuild.BuildLinuxRecorder
// Output goes to build/ (override with -playcastOut <dir>).

using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Playcast.Editor
{
    public static class PlaycastBuild
    {
        const string k_AppName = "Boss Room Highlight Reel";
        const string k_PackageId = "io.playcast.reel.bossroom";
        const string k_Version = "0.1.0";

        static string OutDir()
        {
            var args = System.Environment.GetCommandLineArgs();
            int i = System.Array.IndexOf(args, "-playcastOut");
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : "build";
        }

        static string[] Scenes() => EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();

        public static void BuildAndroid()
        {
            EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Android, BuildTarget.Android);
            PlayerSettings.productName = k_AppName;
            PlayerSettings.bundleVersion = k_Version;
            PlayerSettings.SetApplicationIdentifier(BuildTargetGroup.Android, k_PackageId);
            PlayerSettings.Android.bundleVersionCode = 1;

            // Playcast hosts: x86_64 only (IL2CPP). Unity lists it as "x86-64 (Chrome OS)".
            PlayerSettings.SetScriptingBackend(BuildTargetGroup.Android, ScriptingImplementation.IL2CPP);
            PlayerSettings.Android.targetArchitectures = AndroidArchitecture.X86_64;
            PlayerSettings.Android.minSdkVersion = AndroidSdkVersions.AndroidApiLevel24;
            PlayerSettings.Android.targetSdkVersion = AndroidSdkVersions.AndroidApiLevelAuto;

            // Landscape only.
            PlayerSettings.defaultInterfaceOrientation = UIOrientation.LandscapeLeft;
            PlayerSettings.allowedAutorotateToPortrait = false;
            PlayerSettings.allowedAutorotateToPortraitUpsideDown = false;
            PlayerSettings.allowedAutorotateToLandscapeLeft = true;
            PlayerSettings.allowedAutorotateToLandscapeRight = true;

            // The game hosts a local (127.0.0.1) netcode session, and Android needs the INTERNET
            // permission to open any socket, loopback included. No outside server is contacted.
            PlayerSettings.Android.forceInternetPermission = true;

            // One self-contained APK, ASTC textures, no app bundle, no split binary.
            EditorUserBuildSettings.buildAppBundle = false;
            EditorUserBuildSettings.exportAsGoogleAndroidProject = false;
            EditorUserBuildSettings.androidBuildSubtarget = MobileTextureSubtarget.ASTC;
            PlayerSettings.Android.useAPKExpansionFiles = false;

            var outPath = Path.Combine(OutDir(), "Android", "BossRoom-HighlightReel-x86_64.apk");
            Build(new BuildPlayerOptions
            {
                scenes = Scenes(),
                locationPathName = outPath,
                target = BuildTarget.Android,
                targetGroup = BuildTargetGroup.Android,
                options = BuildOptions.None,
            });
        }

        // Desktop build used only to render the preview video (run with -playcast-record <dir>).
        public static void BuildLinuxRecorder()
        {
            EditorUserBuildSettings.SwitchActiveBuildTarget(BuildTargetGroup.Standalone, BuildTarget.StandaloneLinux64);
            PlayerSettings.productName = k_AppName;
            PlayerSettings.SetScriptingBackend(BuildTargetGroup.Standalone, ScriptingImplementation.Mono2x);
            PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
            PlayerSettings.defaultScreenWidth = 1920;
            PlayerSettings.defaultScreenHeight = 1080;
            PlayerSettings.resizableWindow = false;
            PlayerSettings.runInBackground = true;
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.StandaloneLinux64, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.StandaloneLinux64, new[] { UnityEngine.Rendering.GraphicsDeviceType.OpenGLCore, UnityEngine.Rendering.GraphicsDeviceType.Vulkan });

            var outPath = Path.Combine(OutDir(), "Linux", "BossRoomReel.x86_64");
            Build(new BuildPlayerOptions
            {
                scenes = Scenes(),
                locationPathName = outPath,
                target = BuildTarget.StandaloneLinux64,
                targetGroup = BuildTargetGroup.Standalone,
                options = BuildOptions.None,
            });
        }

        static void Build(BuildPlayerOptions opts)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(opts.locationPathName));
            Debug.Log($"[Playcast] Building {opts.target} -> {opts.locationPathName} ({opts.scenes.Length} scenes)");
            BuildReport report = BuildPipeline.BuildPlayer(opts);
            var sum = report.summary;
            Debug.Log($"[Playcast] Result {sum.result}, {sum.totalSize / (1024 * 1024)} MB, {sum.totalTime}, errors {sum.totalErrors}");
            if (Application.isBatchMode) EditorApplication.Exit(sum.result == BuildResult.Succeeded ? 0 : 1);
        }
    }
}
