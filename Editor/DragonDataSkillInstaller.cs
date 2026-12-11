using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Kekchpek.DragonData.Editor
{
    [InitializeOnLoad]
    internal static class DragonDataSkillInstaller
    {
        private static readonly Skill[] Skills =
        {
            new Skill("com.kekchpek.dragon-data", "dragondata", "Dragon Data"),
            new Skill("com.kekchpek.dragon-data.networking", "dragondata-networking", "Dragon Data Networking")
        };

        static DragonDataSkillInstaller()
        {
            if (Application.isBatchMode)
                return;

            Events.registeredPackages += OnPackagesRegistered;
            ScheduleCheck();
        }

        private static void OnPackagesRegistered(PackageRegistrationEventArgs changes)
        {
            foreach (var skill in Skills)
            {
                var previousPackage = changes.changedFrom.FirstOrDefault(package => package.name == skill.PackageName);
                if (previousPackage != null)
                {
                    skill.PreviousRegisteredVersion ??= previousPackage.version;
                    ScheduleCheck();
                }
                else if (changes.added.Any(package => package.name == skill.PackageName))
                {
                    ScheduleCheck();
                }
            }
        }

        private static void ScheduleCheck()
        {
            EditorApplication.delayCall -= CheckForSkills;
            EditorApplication.delayCall += CheckForSkills;
        }

        private static void CheckForSkills()
        {
            var projectRoot = Path.GetDirectoryName(Application.dataPath);
            foreach (var skill in Skills)
                CheckForSkill(projectRoot, skill);
        }

        private static void CheckForSkill(string projectRoot, Skill skill)
        {
            var previousRegisteredVersion = skill.PreviousRegisteredVersion;
            skill.PreviousRegisteredVersion = null;
            var package = PackageInfo.FindForPackageName(skill.PackageName);
            if (package == null || string.IsNullOrEmpty(package.version))
                return;

            var templatePath = Path.Combine(package.resolvedPath, "SKILL_TEMPLATE.md");
            if (!File.Exists(templatePath))
                return;

            var skillPath = GetSkillPath(projectRoot, skill.FolderName);
            var version = package.version;
            var promptedKey = skill.PreferencePrefix + "promptedVersion";
            var acknowledgedKey = skill.PreferencePrefix + "acknowledgedVersion:" + projectRoot;
            var dismissedKey = skill.PreferencePrefix + "dismissedVersion:" + projectRoot;
            var acknowledgedVersion = EditorPrefs.GetString(acknowledgedKey);
            if (string.IsNullOrEmpty(acknowledgedVersion))
            {
                // A live upgrade can introduce the installer before it has saved any preferences.
                acknowledgedVersion = previousRegisteredVersion ?? version;
                EditorPrefs.SetString(acknowledgedKey, acknowledgedVersion);
            }
            var dismissedVersion = EditorPrefs.GetString(dismissedKey);
            if (!string.IsNullOrEmpty(dismissedVersion) && dismissedVersion != version)
                EditorPrefs.DeleteKey(dismissedKey);

            if (SessionState.GetString(promptedKey, "") == version ||
                !ShouldPrompt(skillPath, version, dismissedVersion, acknowledgedVersion))
                return;

            SessionState.SetString(promptedKey, version);
            var hasSkill = File.Exists(skillPath);
            var dialogTitle = $"{skill.DisplayName} Skill";
            var message = hasSkill
                ? $"{skill.DisplayName} {version} includes a skill update. Install it to replace this project's existing skill."
                : $"Install the {skill.DisplayName} skill in this project to give coding agents guidance on using the package.";

            switch (EditorUtility.DisplayDialogComplex(dialogTitle, message, "Install", "Close", "Don't Ask Again"))
            {
                case 0:
                    try
                    {
                        Install(skillPath, templatePath, replaceExisting: hasSkill);
                    }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                    {
                        Debug.LogWarning($"{skill.DisplayName} could not install its project skill: {error.Message}");
                        EditorUtility.DisplayDialog(dialogTitle,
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

        internal static bool ShouldPrompt(string skillPath, string packageVersion, string dismissedVersion,
            string previousVersion)
            => packageVersion != dismissedVersion &&
               ((!string.IsNullOrEmpty(previousVersion) && previousVersion != packageVersion) ||
                !File.Exists(skillPath));

        internal static string GetSkillPath(string projectRoot, string skillName)
            => Path.Combine(projectRoot, ".agents", "skills", skillName, "SKILL.md");

        internal static bool Install(string skillPath, string templatePath, bool replaceExisting = false)
        {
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

        private sealed class Skill
        {
            internal readonly string PackageName;
            internal readonly string FolderName;
            internal readonly string DisplayName;
            internal readonly string PreferencePrefix;
            internal string PreviousRegisteredVersion;

            internal Skill(string packageName, string folderName, string displayName)
            {
                PackageName = packageName;
                FolderName = folderName;
                DisplayName = displayName;
                PreferencePrefix = packageName + ".skill.";
            }
        }
    }
}
