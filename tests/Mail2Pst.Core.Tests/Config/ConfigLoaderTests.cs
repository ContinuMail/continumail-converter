// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO;
using Mail2Pst.Core.Config;
using Xunit;

namespace Mail2Pst.Core.Tests.Config;

public class ConfigLoaderTests
{
    private const string SampleJson = """
    {
      "outputs": [
        {
          "name": "Personal",
          "maxSizeMB": 100,
          "folderMapping": "mirror",
          "sources": [
            { "path": "extracted/Inbox.mbox", "type": "mbox" },
            { "path": "extracted/Sent.mbox", "type": "mbox", "targetFolder": "Sent Items" }
          ]
        },
        {
          "name": "Archive",
          "folderMapping": "flatten",
          "sources": [
            { "path": "extracted/old.mbox", "type": "mbox" }
          ]
        }
      ]
    }
    """;

    [Fact]
    public void Load_ParsesOutputsAndSources()
    {
        string tempPath = Path.GetTempFileName();
        File.WriteAllText(tempPath, SampleJson);

        try
        {
            ConversionConfig config = ConfigLoader.Load(tempPath);

            Assert.Equal(2, config.Outputs.Count);

            OutputGroupConfig personal = config.Outputs[0];
            Assert.Equal("Personal", personal.Name);
            Assert.Equal(100, personal.MaxSizeMB);
            Assert.Equal(FolderMappingMode.Mirror, personal.FolderMapping);
            Assert.Equal(2, personal.Sources.Count);
            Assert.Equal("extracted/Inbox.mbox", personal.Sources[0].Path);
            Assert.Equal("mbox", personal.Sources[0].Type);
            Assert.Null(personal.Sources[0].TargetFolder);
            Assert.Equal("Sent Items", personal.Sources[1].TargetFolder);

            OutputGroupConfig archive = config.Outputs[1];
            Assert.Equal(FolderMappingMode.Flatten, archive.FolderMapping);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    [Fact]
    public void Load_OutputGroup_OmittedSizeKeepsOnePst()
    {
        string tempPath = Path.GetTempFileName();
        File.WriteAllText(tempPath, SampleJson);

        try
        {
            ConversionConfig config = ConfigLoader.Load(tempPath);

            Assert.Null(config.Outputs[1].MaxSizeMB);
        }
        finally
        {
            File.Delete(tempPath);
        }
    }

    [Fact]
    public void Load_ParsesTargetFolderPath()
    {
        string json = """
        { "outputs": [ { "name": "Out", "maxSizeMB": 100, "folderMapping": "mirror",
          "sources": [ { "path": "a.mbox", "type": "mbox", "targetFolderPath": ["Accounts", "Work", "Sent"] } ] } ] }
        """;
        string tempPath = Path.GetTempFileName();
        File.WriteAllText(tempPath, json);
        try
        {
            ConversionConfig config = ConfigLoader.Load(tempPath);
            Assert.Equal(new[] { "Accounts", "Work", "Sent" }, config.Outputs[0].Sources[0].TargetFolderPath);
        }
        finally { File.Delete(tempPath); }
    }

    [Fact]
    public void Load_ParsesJunkHandlingFolder()
    {
        string json = """
        { "junkHandling": "Folder", "outputs": [ { "name": "Out", "maxSizeMB": 100,
          "folderMapping": "mirror", "sources": [ { "path": "a.mbox", "type": "mbox" } ] } ] }
        """;
        string tempPath = Path.GetTempFileName();
        File.WriteAllText(tempPath, json);
        try
        {
            ConversionConfig config = ConfigLoader.Load(tempPath);
            Assert.Equal(JunkHandlingMode.Folder, config.JunkHandling);
        }
        finally { File.Delete(tempPath); }
    }

    /// <summary>The names that the app writes (mailConfig in options.ts). An unknown name would be ignored without a word.</summary>
    [Fact]
    public void Load_KnowsTheNamesThatTheAppUses()
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, """
                { "junkHandling": "Category", "dropExpunged": true, "keepOriginals": false, "includeSavedSearches": false, "includeToDoBar": false,
                  "includeAllCategories": true, "detachedFilesFolder": "saved", "profilePath": "p",
                  "outputs": [ { "name": "A", "includeEmptyFolders": false, "folderMapping": "flatten", "sources": [] } ] }
                """);
            ConversionConfig c = ConfigLoader.Load(file);
            Assert.Equal((JunkHandlingMode.Category, true, false, false, false, true, "saved", "p"),
                (c.JunkHandling, c.DropExpunged, c.KeepOriginals, c.IncludeSavedSearches, c.IncludeToDoBar, c.IncludeAllCategories, c.DetachedFilesFolder, c.ProfilePath));
            Assert.Equal((false, FolderMappingMode.Flatten), (c.Outputs[0].IncludeEmptyFolders, c.Outputs[0].FolderMapping));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void DropExpunged_DefaultsToFalse()
        => Assert.False(new ConversionConfig().DropExpunged);

    [Fact]
    public void Load_ParsesDropExpunged()
    {
        string json = """
        { "dropExpunged": true, "outputs": [ { "name": "Out", "maxSizeMB": 100,
          "folderMapping": "mirror", "sources": [ { "path": "a.mbox", "type": "mbox" } ] } ] }
        """;
        string tempPath = Path.GetTempFileName();
        File.WriteAllText(tempPath, json);
        try
        {
            ConversionConfig config = ConfigLoader.Load(tempPath);
            Assert.True(config.DropExpunged);
        }
        finally { File.Delete(tempPath); }
    }

    [Fact]
    public void ProfilePath_DefaultsToNull()
        => Assert.Null(new ConversionConfig().ProfilePath);

    [Fact]
    public void Load_ParsesProfilePath()
    {
        string json = """
        { "profilePath": "/data/tb/profile", "outputs": [ { "name": "Out", "maxSizeMB": 100,
          "folderMapping": "mirror", "sources": [ { "path": "a.mbox", "type": "mbox" } ] } ] }
        """;
        string tempPath = Path.GetTempFileName();
        File.WriteAllText(tempPath, json);
        try
        {
            ConversionConfig config = ConfigLoader.Load(tempPath);
            Assert.Equal("/data/tb/profile", config.ProfilePath);
        }
        finally { File.Delete(tempPath); }
    }
}
