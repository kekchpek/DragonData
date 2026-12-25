using System;
using System.IO;
using System.Text;
using Kekchpek.DragonData.Editor;
using NUnit.Framework;

namespace Kekchpek.DragonData.Tests
{
    public sealed class DragonDataSkillInstallerTests
    {
        private const string CoreSkillName = "dragondata";
        private const string NetworkingSkillName = "dragondata-networking";
        private const string CoreTemplateContents = "---\nname: dragondata\ndescription: Use DragonData in Unity.\n---\n";
        private const string NetworkingTemplateContents =
            "---\nname: dragondata-networking\ndescription: Synchronize DragonData containers.\n---\n";
        private const string UpdatedCoreTemplateContents = "---\nname: dragondata\ndescription: Use DragonData in Unity!\n---\n";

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

        [Test]
        public void MissingSkillPromptsForInstallation()
        {
            Assert.That(ShouldPrompt(coreSkillPath, Encoding.UTF8.GetBytes(CoreTemplateContents)), Is.True);
        }

        [TestCase(CoreSkillName, NetworkingSkillName)]
        [TestCase(NetworkingSkillName, CoreSkillName)]
        public void PromptChecksEachSkillFileIndependently(string installedSkillName, string missingSkillName)
        {
            var installedSkillPath = DragonDataSkillInstaller.GetSkillPath(projectRoot, installedSkillName);
            var missingSkillPath = DragonDataSkillInstaller.GetSkillPath(projectRoot, missingSkillName);
            var installedSkillContents = Encoding.UTF8.GetBytes($"---\nname: {installedSkillName}\n---\n");
            var missingSkillContents = Encoding.UTF8.GetBytes($"---\nname: {missingSkillName}\n---\n");
            Directory.CreateDirectory(Path.GetDirectoryName(installedSkillPath));
            File.WriteAllBytes(installedSkillPath, installedSkillContents);

            Assert.That(ShouldPrompt(installedSkillPath, installedSkillContents), Is.False);
            Assert.That(ShouldPrompt(missingSkillPath, missingSkillContents), Is.True);
        }

        [TestCase(CoreTemplateContents, false)]
        [TestCase(UpdatedCoreTemplateContents, true)]
        [TestCase("---\r\nname: dragondata\r\ndescription: Use DragonData in Unity.\r\n---\r\n", true)]
        public void PromptsWhenInstalledSkillBytesDiffer(string installedSkill, bool shouldPrompt)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(coreSkillPath));
            File.WriteAllBytes(coreSkillPath, Encoding.UTF8.GetBytes(installedSkill));

            Assert.That(ShouldPrompt(coreSkillPath, Encoding.UTF8.GetBytes(CoreTemplateContents)),
                Is.EqualTo(shouldPrompt));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DismissalSuppressesOnlyTheSameTemplateContents(bool skillExists)
        {
            if (skillExists)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(coreSkillPath));
                File.WriteAllText(coreSkillPath, CoreTemplateContents + "Project-specific instructions.\n");
            }

            var dismissedFingerprint = DragonDataSkillInstaller.GetTemplateFingerprint(
                Encoding.UTF8.GetBytes(CoreTemplateContents));
            Assert.That(ShouldPrompt(coreSkillPath, Encoding.UTF8.GetBytes(CoreTemplateContents), dismissedFingerprint),
                Is.False);
            Assert.That(ShouldPrompt(coreSkillPath, Encoding.UTF8.GetBytes(UpdatedCoreTemplateContents), dismissedFingerprint),
                Is.True);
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
            Assert.That(ShouldPrompt(coreSkillPath, File.ReadAllBytes(coreTemplatePath)), Is.False);
            Assert.That(ShouldPrompt(networkingSkillPath, File.ReadAllBytes(networkingTemplatePath)), Is.False);

            const string projectEdits = CoreTemplateContents + "Project-specific instructions.\n";
            File.WriteAllText(coreSkillPath, projectEdits);
            Assert.That(ShouldPrompt(coreSkillPath, File.ReadAllBytes(coreTemplatePath)), Is.True);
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

        private static bool ShouldPrompt(string skillPath, byte[] templateContents, string dismissedFingerprint = "")
        {
            var fingerprint = DragonDataSkillInstaller.GetTemplateFingerprint(templateContents);
            return DragonDataSkillInstaller.ShouldPrompt(skillPath, templateContents, fingerprint, dismissedFingerprint);
        }
    }
}
