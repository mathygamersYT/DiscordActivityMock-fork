using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace DiscordActivityMockV2.Tests
{
    public class QuestGameLauncherTests
    {
        private static ActivityItem Item(string name, string exe) => new() { name = name, folder = "Folder", exe = exe };

        [Theory]
        [InlineData("Warframe", "warframe.exe", "Warframe", "warframe")]
        [InlineData("warframe", "Warframe.EXE", "WARFRAME", "Warframe")]
        [InlineData("VALORANT", "VALORANT-Win64-Shipping", "valorant", "VALORANT-Win64-Shipping")]
        public void FindCatalogExeNameMatchesCaseInsensitivelyAndNormalizes(string catalogName, string catalogExe, string query, string expected)
        {
            var catalog = new[] { Item(catalogName, catalogExe) };

            Assert.Equal(expected, QuestGameLauncher.FindCatalogExeName(catalog, query));
        }

        [Fact]
        public void FindCatalogExeNameTrimsSurroundingWhitespace()
        {
            var catalog = new[] { Item("  Warframe  ", "warframe.exe") };

            Assert.Equal("warframe", QuestGameLauncher.FindCatalogExeName(catalog, "Warframe"));
        }

        [Fact]
        public void FindCatalogExeNameReturnsNullWhenAppIsNotInCatalog()
        {
            var catalog = new[] { Item("Warframe", "warframe.exe") };

            Assert.Null(QuestGameLauncher.FindCatalogExeName(catalog, "Genshin Impact"));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void FindCatalogExeNameReturnsNullForEmptyInput(string? appName)
        {
            var catalog = new[] { Item("Warframe", "warframe.exe") };

            Assert.Null(QuestGameLauncher.FindCatalogExeName(null, appName));
            Assert.Null(QuestGameLauncher.FindCatalogExeName(catalog, null));
            Assert.Null(QuestGameLauncher.FindCatalogExeName(catalog, appName));
        }

        [Theory]
        [InlineData("CON")]
        [InlineData("a/b")]
        [InlineData("..")]
        [InlineData("name.")]
        public void FindCatalogExeNameReturnsNullWhenExeNameIsInvalid(string invalidExe)
        {
            var catalog = new[] { Item("Warframe", invalidExe) };

            Assert.Null(QuestGameLauncher.FindCatalogExeName(catalog, "Warframe"));
        }

        [Fact]
        public void FindCatalogExeNameReturnsNullWhenMatchHasEmptyExe()
        {
            var catalog = new[] { Item("Warframe", "") };

            Assert.Null(QuestGameLauncher.FindCatalogExeName(catalog, "Warframe"));
        }

        [Fact]
        public async Task LaunchAsyncReturnsNullForUnknownAppWithoutTouchingDisk()
        {
            string sessionRoot = Path.Combine(Path.GetTempPath(), "DiscordActivityMockV2.Tests", Guid.NewGuid().ToString("N"));
            var launcher = new QuestGameLauncher(new[] { Item("Warframe", "warframe.exe") }, sessionRoot);
            try
            {
                Process? process = await launcher.LaunchAsync("NotInCatalog", CancellationToken.None);

                Assert.Null(process);
                Assert.False(Directory.Exists(sessionRoot)); // The catalog check must fail before any folder is created.
            }
            finally
            {
                launcher.Dispose();
            }
        }
    }
}