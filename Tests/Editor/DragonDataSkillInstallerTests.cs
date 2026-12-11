using System;
using System.IO;
using Kekchpek.DragonData.Editor;
using NUnit.Framework;

namespace Kekchpek.DragonData.Tests
{
    public sealed class DragonDataSkillInstallerTests
    {
        private const string CurrentVersion = "0.2.0";
        private const string PreviousVersion = "0.1.0";
        private const string CoreSkillName = "dragondata";
        private const string NetworkingSkillName = "dragondata-networking";
        private const string CoreTemplateContents = "---\nname: dragondata\ndescription: Use DragonData in Unity.\n---\n";
        private const string NetworkingTemplateContents =
            "---\nname: dragondata-networking\ndescription: Synchronize DragonData containers.\n---\n";

        private string projectRoot;
        private string coreSkillPath;
        private string networkingSkillPath;

        [SetUp]
        public void SetUp()
        {
            projectRoot = Path.Combine(Path.GetTempPath(), $"dragondata-skill-{Guid.NewGuid():N}");
            coreSkillPath = DragonDataSkillInstaller.GetSkillPath(projectRoot, CoreSkillName);
            networkingSkillPath = DragonDataSkillInstaller.GetSkillPath(projectRoot, NetworkingSkillName);
            Directory.CreateDirectory(projectRoot);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(projectRoot, recursive: true);
        }

        [TestCase(CoreSkillName)]
        [TestCase(NetworkingSkillName)]
        public void SkillPathUsesItsOwnProjectSkillDirectory(string skillName)
        {
            Assert.That(DragonDataSkillInstaller.GetSkillPath(projectRoot, skillName),
                Is.EqualTo(Path.Combine(projectRoot, ".agents", "skills", skillName, "SKILL.md")));
        }

        [TestCase("", "", true)]
        [TestCase("", CurrentVersion, true)]
        [TestCase(CurrentVersion, PreviousVersion, false)]
        [TestCase(PreviousVersion, PreviousVersion, true)]
        public void MissingSkillPromptsUnlessCurrentPackageVersionWasDismissed(
            string dismissedVersion, string previousVersion, bool shouldPrompt)
        {
            Assert.That(DragonDataSkillInstaller.ShouldPrompt(coreSkillPath, CurrentVersion, dismissedVersion, previousVersion),
                Is.EqualTo(shouldPrompt));
        }

        [TestCase(CoreSkillName, NetworkingSkillName)]
        [TestCase(NetworkingSkillName, CoreSkillName)]
        public void PromptChecksEachSkillFileIndependently(string installedSkillName, string missingSkillName)
        {
            var installedSkillPath = DragonDataSkillInstaller.GetSkillPath(projectRoot, installedSkillName);
            var missingSkillPath = DragonDataSkillInstaller.GetSkillPath(projectRoot, missingSkillName);
            Directory.CreateDirectory(Path.GetDirectoryName(installedSkillPath));
            Assert.That(DragonDataSkillInstaller.ShouldPrompt(installedSkillPath, CurrentVersion, "", ""), Is.True);

            File.WriteAllText(installedSkillPath, $"---\nname: {installedSkillName}\n---\n");
            Assert.That(DragonDataSkillInstaller.ShouldPrompt(installedSkillPath, CurrentVersion, "", ""), Is.False);
            Assert.That(DragonDataSkillInstaller.ShouldPrompt(missingSkillPath, CurrentVersion, "", ""), Is.True);
        }

        [TestCase("", CurrentVersion, false)]
        [TestCase("", PreviousVersion, true)]
        [TestCase(PreviousVersion, PreviousVersion, true)]
        [TestCase(CurrentVersion, PreviousVersion, false)]
        public void ChangedPackageVersionCanPromptWithAnInstalledSkill(
            string dismissedVersion, string previousVersion, bool shouldPrompt)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(coreSkillPath));
            File.WriteAllText(coreSkillPath, CoreTemplateContents);

            Assert.That(DragonDataSkillInstaller.ShouldPrompt(coreSkillPath, CurrentVersion, dismissedVersion, previousVersion),
                Is.EqualTo(shouldPrompt));
        }

        [Test]
        public void InstallCopiesBothTemplatesAndPreservesAnExistingSkill()
        {
            var coreTemplatePath = Path.Combine(projectRoot, "CoreTemplate.md");
            var networkingTemplatePath = Path.Combine(projectRoot, "NetworkingTemplate.md");
            File.WriteAllText(coreTemplatePath, CoreTemplateContents);
            File.WriteAllText(networkingTemplatePath, NetworkingTemplateContents);

            Assert.That(DragonDataSkillInstaller.Install(coreSkillPath, coreTemplatePath), Is.True);
            Assert.That(DragonDataSkillInstaller.Install(networkingSkillPath, networkingTemplatePath), Is.True);
            CollectionAssert.AreEqual(File.ReadAllBytes(coreTemplatePath), File.ReadAllBytes(coreSkillPath));
            CollectionAssert.AreEqual(File.ReadAllBytes(networkingTemplatePath), File.ReadAllBytes(networkingSkillPath));
            Assert.That(DragonDataSkillInstaller.ShouldPrompt(coreSkillPath, CurrentVersion, "", ""), Is.False);
            Assert.That(DragonDataSkillInstaller.ShouldPrompt(networkingSkillPath, CurrentVersion, "", ""), Is.False);

            const string projectEdits = CoreTemplateContents + "Project-specific instructions.\n";
            File.WriteAllText(coreSkillPath, projectEdits);
            Assert.That(DragonDataSkillInstaller.Install(coreSkillPath, coreTemplatePath), Is.False);
            Assert.That(File.ReadAllText(coreSkillPath), Is.EqualTo(projectEdits));
            Assert.That(File.ReadAllText(networkingSkillPath), Is.EqualTo(NetworkingTemplateContents));
        }

        [Test]
        public void RequestedUpdateOnlyReplacesTheSelectedSkillAndMissingTemplateLeavesItIntact()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(coreSkillPath));
            Directory.CreateDirectory(Path.GetDirectoryName(networkingSkillPath));
            File.WriteAllText(coreSkillPath, CoreTemplateContents);
            File.WriteAllText(networkingSkillPath, NetworkingTemplateContents);
            var templatePath = Path.Combine(projectRoot, "NetworkingTemplate.md");

            Assert.Catch<IOException>(() => DragonDataSkillInstaller.Install(networkingSkillPath, templatePath, replaceExisting: true));
            Assert.That(File.ReadAllText(networkingSkillPath), Is.EqualTo(NetworkingTemplateContents));

            File.WriteAllText(templatePath, NetworkingTemplateContents + "Updated package instructions.\n");
            Assert.That(DragonDataSkillInstaller.Install(networkingSkillPath, templatePath, replaceExisting: true), Is.True);
            CollectionAssert.AreEqual(File.ReadAllBytes(templatePath), File.ReadAllBytes(networkingSkillPath));
            Assert.That(File.ReadAllText(coreSkillPath), Is.EqualTo(CoreTemplateContents));
        }
    }
}
