using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Kekchpek.DragonData.Editor
{
    [InitializeOnLoad]
    internal sealed class DragonDataSkillInstaller : AssetPostprocessor
    {
        private const string TemplateFileName = "SKILL_TEMPLATE.md";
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
            var affectedPackages = changes.added.Concat(changes.changedFrom);
            if (affectedPackages.Any(package => Skills.Any(skill => skill.PackageName == package.name)))
                ScheduleCheck();
        }

        private static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets,
            string[] movedAssets, string[] movedFromAssetPaths)
        {
            if (Application.isBatchMode)
                return;

            foreach (var skill in Skills)
            {
                var assetPath = $"Packages/{skill.PackageName}/{TemplateFileName}";
                if (!importedAssets.Contains(assetPath) && !movedAssets.Contains(assetPath))
                    continue;

                ScheduleCheck();
                return;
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
            {
                try
                {
                    CheckForSkill(projectRoot, skill);
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                {
                    Debug.LogWarning($"{skill.DisplayName} could not check its project skill: {error.Message}");
                }
            }
        }

        private static void CheckForSkill(string projectRoot, Skill skill)
        {
            var package = PackageInfo.FindForPackageName(skill.PackageName);
            if (package == null)
                return;

            var templatePath = Path.Combine(package.resolvedPath, TemplateFileName);
            if (!File.Exists(templatePath))
                return;

            var skillPath = GetSkillPath(projectRoot, skill.FolderName);
            var templateContents = File.ReadAllBytes(templatePath);
            var templateFingerprint = GetTemplateFingerprint(templateContents);
            var promptedKey = skill.PreferencePrefix + "promptedTemplate";
            var dismissedKey = skill.PreferencePrefix + "dismissedTemplate:" + projectRoot;
            if (SessionState.GetString(promptedKey, "") == templateFingerprint ||
                !ShouldPrompt(skillPath, templateContents, templateFingerprint, EditorPrefs.GetString(dismissedKey)))
                return;

            SessionState.SetString(promptedKey, templateFingerprint);
            var hasSkill = File.Exists(skillPath);
            var dialogTitle = $"{skill.DisplayName} Skill";
            var message = hasSkill
                ? $"The installed {skill.DisplayName} skill differs from the packaged copy. Update it to replace the installed file."
                : $"Install the {skill.DisplayName} skill in this project to give coding agents guidance on using the package.";

            var action = hasSkill ? "Update" : "Install";
            switch (EditorUtility.DisplayDialogComplex(dialogTitle, message, action, "Close", "Don't Ask Again"))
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
                    }
                    break;
                case 2:
                    EditorPrefs.SetString(dismissedKey, templateFingerprint);
                    break;
            }
        }

        internal static bool ShouldPrompt(string skillPath, byte[] templateContents, string templateFingerprint,
            string dismissedFingerprint)
            => templateFingerprint != dismissedFingerprint &&
                (!File.Exists(skillPath) || !File.ReadAllBytes(skillPath).AsSpan().SequenceEqual(templateContents));

        internal static string GetTemplateFingerprint(byte[] templateContents)
        {
            using var hash = SHA256.Create();
            return Convert.ToBase64String(hash.ComputeHash(templateContents));
        }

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
