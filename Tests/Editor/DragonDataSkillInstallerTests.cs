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
        private const string TemplateContents = "---\nname: dragondata\ndescription: Use DragonData in Unity.\n---\n";

        private string projectRoot;
        private string skillPath;

        [SetUp]
        public void SetUp()
        {
            projectRoot = Path.Combine(Path.GetTempPath(), $"dragondata-skill-{Guid.NewGuid():N}");
            skillPath = Path.Combine(projectRoot, ".agents", "skills", "dragondata", "SKILL.md");
            Directory.CreateDirectory(projectRoot);
        }

        [TearDown]
        public void TearDown()
        {
            Directory.Delete(projectRoot, recursive: true);
        }

        [TestCase("", "", true)]
        [TestCase("", CurrentVersion, true)]
        [TestCase(CurrentVersion, PreviousVersion, false)]
        [TestCase(PreviousVersion, PreviousVersion, true)]
        public void MissingSkillPromptsUnlessCurrentPackageVersionWasDismissed(
            string dismissedVersion, string previousVersion, bool shouldPrompt)
        {
            Assert.That(DragonDataSkillInstaller.ShouldPrompt(projectRoot, CurrentVersion, dismissedVersion, previousVersion),
                Is.EqualTo(shouldPrompt));
        }

        [Test]
        public void PromptRecognizesTheSkillFileInTheProject()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(skillPath));
            Assert.That(DragonDataSkillInstaller.ShouldPrompt(projectRoot, CurrentVersion, "", ""), Is.True);

            File.WriteAllText(skillPath, TemplateContents);
            Assert.That(DragonDataSkillInstaller.ShouldPrompt(projectRoot, CurrentVersion, "", ""), Is.False);
        }

        [TestCase("", CurrentVersion, false)]
        [TestCase("", PreviousVersion, true)]
        [TestCase(PreviousVersion, PreviousVersion, true)]
        [TestCase(CurrentVersion, PreviousVersion, false)]
        public void ChangedPackageVersionCanPromptWithAnInstalledSkill(
            string dismissedVersion, string previousVersion, bool shouldPrompt)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(skillPath));
            File.WriteAllText(skillPath, TemplateContents);

            Assert.That(DragonDataSkillInstaller.ShouldPrompt(projectRoot, CurrentVersion, dismissedVersion, previousVersion),
                Is.EqualTo(shouldPrompt));
        }

        [Test]
        public void InstallCopiesTheTemplateAndPreservesAnExistingSkill()
        {
            var templatePath = Path.Combine(projectRoot, "SKILL_TEMPLATE.md");
            File.WriteAllText(templatePath, TemplateContents);

            Assert.That(DragonDataSkillInstaller.Install(projectRoot, templatePath), Is.True);
            CollectionAssert.AreEqual(File.ReadAllBytes(templatePath), File.ReadAllBytes(skillPath));
            Assert.That(DragonDataSkillInstaller.ShouldPrompt(projectRoot, CurrentVersion, "", ""), Is.False);

            const string projectEdits = TemplateContents + "Project-specific instructions.\n";
            File.WriteAllText(skillPath, projectEdits);
            Assert.That(DragonDataSkillInstaller.Install(projectRoot, templatePath), Is.False);
            Assert.That(File.ReadAllText(skillPath), Is.EqualTo(projectEdits));
        }

        [Test]
        public void RequestedUpdateReplacesTheInstalledSkillAndMissingTemplateLeavesItIntact()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(skillPath));
            File.WriteAllText(skillPath, TemplateContents);
            var templatePath = Path.Combine(projectRoot, "SKILL_TEMPLATE.md");

            Assert.Catch<IOException>(() => DragonDataSkillInstaller.Install(projectRoot, templatePath, replaceExisting: true));
            Assert.That(File.ReadAllText(skillPath), Is.EqualTo(TemplateContents));

            File.WriteAllText(templatePath, TemplateContents + "Updated package instructions.\n");
            Assert.That(DragonDataSkillInstaller.Install(projectRoot, templatePath, replaceExisting: true), Is.True);
            CollectionAssert.AreEqual(File.ReadAllBytes(templatePath), File.ReadAllBytes(skillPath));
        }
    }
}
