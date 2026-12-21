using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CSObjectWrapEditor;
using Jyx2.MOD.ModV2;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;
using Tools = Jyx2.Middleware.Tools;

namespace Editor
{
    /// <summary>
    /// 打包工具
    ///
    /// 知大虾 2022/12/03 整体重构
    ///
    /// - 所有的ab包临时生成在_tempAbDir目录中，按不同平台区分
    /// - 不同平台的ab包如果没有修改，不会重复进行生成，这样可以提高打包效率
    /// - 所有勾选“原生MOD”的模组，将会随包发布（在Assert/Mods/{Your Mod Id}/ModSetting.asset中进行配置）
    /// 
    /// </summary>
    public class JynewBuilder
    {
        private string _tempAbDir = "ModBuild";
        [MenuItem("一键打包/Windows64")]
        private static void BuildWindowsMods() => BuildModsForTarget(BuildTarget.StandaloneWindows64);

        [MenuItem("一键打包/MacOS")]
        private static void BuildMacMods() => BuildModsForTarget(BuildTarget.StandaloneOSX);

        [MenuItem("一键打包/Linux")]
        private static void BuildLinuxMods() => BuildModsForTarget(BuildTarget.StandaloneLinux64);

        [MenuItem("一键打包/Android")]
        private static void BuildAndroidMods() => BuildModsForTarget(BuildTarget.Android);

        [MenuItem("一键打包/iOS")]
        private static void BuildIosMods() => BuildModsForTarget(BuildTarget.iOS);

        public static void BuildMods()
        {
            BuildModsForTarget(EditorUserBuildSettings.activeBuildTarget);
        }

        private static void BuildModsForTarget(BuildTarget target)
        {
            if (!BuildPipeline.IsBuildTargetSupported(BuildPipeline.GetBuildTargetGroup(target), target))
                throw new UnityEditor.Build.BuildFailedException($"Unity 未安装目标平台支持：{target}");

            var builder = new JynewBuilder { _tempAbDir = Path.Combine("ModBuild", target.ToString()) };
            Directory.CreateDirectory(builder._tempAbDir);
            var index = Path.Combine(builder._tempAbDir, "native_mods.txt");
            File.Delete(index);
            var mods = builder.BuildNativeModsIndexFiles(target);
            AssetDatabase.SaveAssets();
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            var manifest = builder.GenerateAssetBundlesInTempDirectory(target);
            var bundles = new HashSet<string>(manifest.GetAllAssetBundles());
            foreach (var name in RequiredFiles(mods))
                if (!File.Exists(Path.Combine(builder._tempAbDir, name)) ||
                    (!name.EndsWith(".xml") && !bundles.Contains(name)))
                    throw new UnityEditor.Build.BuildFailedException($"ModBuild 缺少资源：{name}");
            File.WriteAllText(index, string.Join(",", mods));
            Debug.Log($"ModBuild 完成：{builder._tempAbDir}");
        }

        internal static IEnumerable<string> RequiredFiles(string[] mods)
        {
            if (!mods.Contains("jyx2") || !mods.Contains("sample") || !mods.Contains("xiastart_roguelike"))
                throw new UnityEditor.Build.BuildFailedException("原生 MOD 索引缺少必需的模组");
            yield return "base_assets";
            foreach (var id in mods)
            {
                if (string.IsNullOrWhiteSpace(id) || id.Contains("/") || id.Contains("\\") || id.Contains(":"))
                    throw new UnityEditor.Build.BuildFailedException($"无效 MOD ID：{id}");
                yield return id + ".xml";
                yield return id + "_mod";
                yield return id + "_maps";
            }
        }

        public void Build(BuildTarget target, string defaultDirName, string defaultBuildFileName, BuildOptions options = BuildOptions.None)
        {
            string path = EditorUtility.SaveFolderPanel("选择输出目录", "..", defaultDirName);
            if (string.IsNullOrEmpty(path))
                return;

            if (EditorApplication.isCompiling || !string.IsNullOrEmpty(SessionState.GetString(PendingKey, "")))
            {
                Debug.LogError("脚本正在编译或已有打包任务等待重载。");
                return;
            }

            if (EditorUserBuildSettings.activeBuildTarget != target &&
                !EditorUserBuildSettings.SwitchActiveBuildTarget(BuildPipeline.GetBuildTargetGroup(target), target))
            {
                Debug.LogError($"无法切换到目标平台 {target}");
                return;
            }

            Generator.GenAll();
            // 即使生成文件没有变化，也确保重载后才进入 BuildPlayer。
            SessionState.SetString(PendingKey, JsonUtility.ToJson(new PendingBuild
            {
                target = target, path = path, fileName = defaultBuildFileName, options = options
            }));
            EditorUtility.RequestScriptReload();
        }

        private const string PendingKey = "JynewBuilder.PendingBuild";

        [Serializable]
        private class PendingBuild
        {
            public BuildTarget target;
            public string path;
            public string fileName;
            public BuildOptions options;
        }

        [InitializeOnLoadMethod]
        private static void ResumeAfterReload()
        {
            if (!string.IsNullOrEmpty(SessionState.GetString(PendingKey, "")))
                EditorApplication.delayCall += ResumeBuild;
        }

        private static void ResumeBuild()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating)
            {
                EditorApplication.delayCall += ResumeBuild;
                return;
            }

            var json = SessionState.GetString(PendingKey, "");
            if (string.IsNullOrEmpty(json)) return;
            SessionState.EraseString(PendingKey);
            var request = JsonUtility.FromJson<PendingBuild>(json);
            if (EditorUtility.scriptCompilationFailed || EditorUserBuildSettings.activeBuildTarget != request.target)
            {
                Debug.LogError("脚本编译失败或目标平台已变化，取消打包。");
                return;
            }
            new JynewBuilder().BuildToPath(request.target, request.path, request.fileName, request.options);
        }

        public bool BuildToPath(BuildTarget target, string path, string defaultBuildFileName, BuildOptions options = BuildOptions.None, bool openExplorer = true)
        {
            if (string.IsNullOrEmpty(path))
            {
                Debug.LogError("打包失败：输出路径为空");
                return false;
            }

            try
            {
                Directory.CreateDirectory(path);

                var targetGroup = BuildPipeline.GetBuildTargetGroup(target);
                if (EditorUserBuildSettings.activeBuildTarget != target)
                {
                    EditorUserBuildSettings.SwitchActiveBuildTarget(targetGroup, target);
                }

                //设置版本号
                string currentDate = DateTime.Now.ToString("yyyyMMdd");
                PlayerSettings.bundleVersion = currentDate;

                //打包
                string buildPath = string.IsNullOrEmpty(defaultBuildFileName) ? path : Path.Combine(path, defaultBuildFileName);
                BuildReport report = BuildPipeline.BuildPlayer(EditorBuildSettings.scenes, buildPath, target, options);
                var summary = report.summary;
                Debug.Log($"[JynewBuilder] BuildReport result={summary.result}, errors={summary.totalErrors}, warnings={summary.totalWarnings}, size={summary.totalSize}, time={summary.totalTime.TotalSeconds:F1}s, path={buildPath}");

                bool succeeded = summary.result == BuildResult.Succeeded;
                if (succeeded)
                {
                    Debug.Log($"<color=green>打包完成！目标平台={target} 生成位置={buildPath}</color>");
                    if (openExplorer)
                    {
                        Tools.openURL(path);
                    }
                }
                else
                {
                    Debug.LogError($"打包失败：BuildResult={summary.result}, totalErrors={summary.totalErrors}");
                }
                return succeeded;
            }
            catch (Exception e)
            {
                Debug.LogError("打包失败：" + e.ToString());
                return false;
            }
        }

        private string[] BuildNativeModsIndexFiles(BuildTarget target)
        {
            List<string> nativeMods = new List<string>();
            var editorModLoader = new GameModEditorLoader();
            var modList = editorModLoader.LoadModsSync();
            foreach (var mod in modList)
            {
                var editorMod = (GameModEditor) mod;
                if (editorMod == null) continue;
                var modConfig = editorMod.RootConfig;

                if (modConfig == null) continue;
                
                //生成配置表
                modConfig.GenerateConfigs();
                
                var modInfo = CreateModInfo(modConfig, target);

                var xmlContent = Tools.SerializeXML(modInfo);
                
                File.WriteAllText(Path.Combine(_tempAbDir, modInfo.Id + ".xml"), xmlContent);
                if (modConfig.IsNativeMod)
                    nativeMods.Add(modInfo.Id);
            }
            return nativeMods.ToArray();
        }

        public static GameModInfo CreateModInfo(MODRootConfig config, BuildTarget target)
        {
            var modInfo = config.CreateModInfo();
            switch (target)
            {
                case BuildTarget.Android:
                    modInfo.Platform = GameModBuildPlatform.Android;
                    break;
                case BuildTarget.StandaloneWindows64:
                    modInfo.Platform = GameModBuildPlatform.Windows;
                    break;
                case BuildTarget.StandaloneOSX:
                    modInfo.Platform = GameModBuildPlatform.MacOS;
                    break;
                case BuildTarget.iOS:
                    modInfo.Platform = GameModBuildPlatform.IOS;
                    break;
                default:
                    modInfo.Platform = GameModBuildPlatform.Unknown;
                    break;
            }

            return modInfo;
        }

        private AssetBundleManifest GenerateAssetBundlesInTempDirectory(BuildTarget target)
        {
            var manifest = BuildPipeline.BuildAssetBundles(_tempAbDir, BuildAssetBundleOptions.ChunkBasedCompression, target);
            if (manifest == null)
            {
                throw new Exception("BuildPipeline.BuildAssetBundles 返回 null（AB 打包失败）");
            }
            return manifest;
        }
    }

    public sealed class ModBuildPlayerProcessor : UnityEditor.Build.BuildPlayerProcessor
    {
        public override void PrepareForBuild(UnityEditor.Build.BuildPlayerContext context)
        {
            // Unity automatically includes this directory in addition to registered files.
            const string legacy = "Assets/StreamingAssets";
            if (Directory.Exists(legacy) && Directory.EnumerateFiles(legacy, "*", SearchOption.AllDirectories)
                    .Any(file => !file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)))
                throw new UnityEditor.Build.BuildFailedException("请先移出 Assets/StreamingAssets 中的旧资源，避免混入其他平台的文件。");

            var dir = Path.Combine("ModBuild", context.BuildPlayerOptions.target.ToString());
            var index = Path.Combine(dir, "native_mods.txt");
            if (!File.Exists(index))
                throw new UnityEditor.Build.BuildFailedException($"缺少 {index}，请先在「一键打包」中选择对应平台生成资源。");
            var mods = File.ReadAllText(index).Trim().Split(',');
            foreach (var name in JynewBuilder.RequiredFiles(mods).Concat(new[] { "native_mods.txt" }))
            {
                var source = Path.Combine(dir, name);
                if (!File.Exists(source) || new FileInfo(source).Length == 0)
                    throw new UnityEditor.Build.BuildFailedException($"缺少或为空：{source}，请在「一键打包」中选择对应平台重新生成资源。");
                context.AddAdditionalPathToStreamingAssets(source, name);
            }
            var info = Path.Combine(dir, "build_info");
            File.WriteAllText(info, $"Build from {SystemInfo.deviceName} at {DateTime.Now}");
            context.AddAdditionalPathToStreamingAssets(info, "build_info");
        }
    }
}
