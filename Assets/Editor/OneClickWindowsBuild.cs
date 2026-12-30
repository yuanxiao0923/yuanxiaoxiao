using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

/// <summary>
/// 一键构建 Windows x64 可执行程序。
/// 菜单入口：MateEngine > Build Windows (One Click)
/// 命令行入口：-executeMethod OneClickWindowsBuild.BuildFromCommandLine
/// </summary>
public static class OneClickWindowsBuild
{
    private const string MainScene = "Assets/MATE ENGINE - Scenes/Mate Engine Main.unity";
    private const string OutputDirName = "Builds/Windows";
    private const string ExeName = "MateEngineX.exe";

    [MenuItem("MateEngine/Build Windows (One Click)")]
    public static void Build()
    {
        TryBuild(out _);
    }

    /// <summary>供命令行批处理调用，构建失败时返回非零退出码。</summary>
    public static void BuildFromCommandLine()
    {
        bool ok = TryBuild(out _);
        EditorApplication.Exit(ok ? 0 : 1);
    }

    private static bool TryBuild(out string exePath)
    {
        exePath = string.Empty;

        if (!File.Exists(MainScene))
        {
            Debug.LogError("[OneClickBuild] 主场景不存在: " + MainScene);
            return false;
        }

        // EditorBuildSettings 里 m_Scenes 是空的，必须先注册主场景
        List<EditorBuildSettingsScene> scenes = EditorBuildSettings.scenes.ToList();
        int idx = scenes.FindIndex(s => s.path == MainScene);
        if (idx >= 0)
            scenes[idx] = new EditorBuildSettingsScene(MainScene, true);
        else
            scenes.Add(new EditorBuildSettingsScene(MainScene, true));
        EditorBuildSettings.scenes = scenes.ToArray();

        string projectRoot = Directory.GetParent(Application.dataPath).FullName;
        string outputDir = Path.Combine(projectRoot, OutputDirName);
        Directory.CreateDirectory(outputDir);
        exePath = Path.Combine(outputDir, ExeName);

        var options = new BuildPlayerOptions
        {
            scenes = new[] { MainScene },
            locationPathName = exePath,
            target = BuildTarget.StandaloneWindows64,
            options = BuildOptions.None
        };

        Debug.Log("[OneClickBuild] 开始构建 -> " + exePath);
        BuildReport report = BuildPipeline.BuildPlayer(options);
        BuildSummary summary = report.summary;
        Debug.Log("[OneClickBuild] 结果=" + summary.result
                  + " | 耗时=" + summary.totalTime
                  + " | 大小=" + (summary.totalSize / (1024 * 1024)) + " MB");

        if (summary.result != BuildResult.Succeeded)
        {
            Debug.LogError("[OneClickBuild] 构建失败，查看 Console 中的具体错误。");
            return false;
        }

        Debug.Log("[OneClickBuild] 完成: " + exePath);
        return true;
    }
}
