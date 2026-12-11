using System;
using System.IO;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Kekchpek.DragonData.Editor
{
    [InitializeOnLoad]
    internal static class DragonDataSkillInstaller
    {
        private const string PackageName = "com.kekchpek.dragon-data";
        private const string PreferencePrefix = PackageName + ".skill.";
        private const string PromptedVersionKey = PreferencePrefix + "promptedVersion";
        private const string DialogTitle = "DragonData Skill";

        private static string previousRegisteredVersion;

        static DragonDataSkillInstaller()
        {
            if (Application.isBatchMode)
                return;

            Events.registeredPackages += OnPackagesRegistered;
            ScheduleCheck();
        }

        private static void OnPackagesRegistered(PackageRegistrationEventArgs changes)
        {
            foreach (var package in changes.changedFrom)
            {
                if (package.name != PackageName)
                    continue;

                previousRegisteredVersion = package.version;
                ScheduleCheck();
                return;
            }

            foreach (var package in changes.added)
            {
                if (package.name != PackageName)
                    continue;

                ScheduleCheck();
                return;
            }
        }

        private static void ScheduleCheck()
        {
            EditorApplication.delayCall -= CheckForSkill;
            EditorApplication.delayCall += CheckForSkill;
        }

        private static void CheckForSkill()
        {
            var package = PackageInfo.FindForAssembly(typeof(DragonDataSkillInstaller).Assembly);
            if (package == null || string.IsNullOrEmpty(package.version))
                return;

            var projectRoot = Path.GetDirectoryName(Application.dataPath);
            var version = package.version;
            var acknowledgedKey = PreferencePrefix + "acknowledgedVersion:" + projectRoot;
            var dismissedKey = PreferencePrefix + "dismissedVersion:" + projectRoot;
            var acknowledgedVersion = EditorPrefs.GetString(acknowledgedKey);
            if (string.IsNullOrEmpty(acknowledgedVersion))
            {
                // A live upgrade can introduce the installer before it has saved any preferences.
                acknowledgedVersion = previousRegisteredVersion ?? version;
                EditorPrefs.SetString(acknowledgedKey, acknowledgedVersion);
            }
            previousRegisteredVersion = null;

            var dismissedVersion = EditorPrefs.GetString(dismissedKey);
            if (!string.IsNullOrEmpty(dismissedVersion) && dismissedVersion != version)
                EditorPrefs.DeleteKey(dismissedKey);

            if (SessionState.GetString(PromptedVersionKey, "") == version ||
                !ShouldPrompt(projectRoot, version, dismissedVersion, acknowledgedVersion))
                return;

            SessionState.SetString(PromptedVersionKey, version);
            var hasSkill = File.Exists(GetSkillPath(projectRoot));
            var message = hasSkill
                ? $"DragonData {version} includes a skill update. Install it to replace this project's existing DragonData skill."
                : "Install the DragonData skill in this project to give coding agents guidance on using DragonData.";

            switch (EditorUtility.DisplayDialogComplex(DialogTitle, message, "Install", "Close", "Don't Ask Again"))
            {
                case 0:
                    try
                    {
                        Install(projectRoot, Path.Combine(package.resolvedPath, "SKILL_TEMPLATE.md"),
                            replaceExisting: hasSkill);
                    }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                    {
                        Debug.LogWarning($"DragonData could not install its project skill: {error.Message}");
                        EditorUtility.DisplayDialog(DialogTitle,
                            "The skill could not be installed. Check the Unity Console for details.", "Close");
                        return;
                    }
                    break;
                case 2:
                    EditorPrefs.SetString(dismissedKey, version);
                    break;
                default:
                    return;
            }

            EditorPrefs.SetString(acknowledgedKey, version);
        }

        internal static bool ShouldPrompt(string projectRoot, string packageVersion, string dismissedVersion,
            string previousVersion)
            => packageVersion != dismissedVersion &&
               ((!string.IsNullOrEmpty(previousVersion) && previousVersion != packageVersion) ||
                !File.Exists(GetSkillPath(projectRoot)));

        internal static string GetSkillPath(string projectRoot)
            => Path.Combine(projectRoot, ".agents", "skills", "dragondata", "SKILL.md");

        internal static bool Install(string projectRoot, string templatePath, bool replaceExisting = false)
        {
            var skillPath = GetSkillPath(projectRoot);
            if (!replaceExisting && File.Exists(skillPath))
                return false;

            var skillDirectory = Path.GetDirectoryName(skillPath);
            Directory.CreateDirectory(skillDirectory);
            var temporaryPath = Path.Combine(skillDirectory, $".{Guid.NewGuid():N}.tmp");
            try
            {
                File.Copy(templatePath, temporaryPath);
                if (replaceExisting && File.Exists(skillPath))
                    File.Replace(temporaryPath, skillPath, null);
                else
                    File.Move(temporaryPath, skillPath);
                return true;
            }
            catch (IOException) when (!replaceExisting && File.Exists(skillPath))
            {
                return false;
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
