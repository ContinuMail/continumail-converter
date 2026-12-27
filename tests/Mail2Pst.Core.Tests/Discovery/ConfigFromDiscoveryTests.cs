// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Discovery;
using Xunit;

namespace Mail2Pst.Core.Tests.Discovery;

public class ConfigFromDiscoveryTests
{
    private static DiscoveryResult Discovery() => new(
        Root: "/data/tb/profile",
        Layout: "thunderbird-profile",
        Sources: new[]
        {
            new DiscoveredSource("/p/Inbox", "mbox", new[] { "Local Folders", "Inbox" }, "Inbox", 10, "/p/Inbox.msf"),
            new DiscoveredSource("/p/Sent", "mbox", new[] { "Local Folders", "Sent" }, "Sent", 5, null),
        },
        Warnings: Array.Empty<DiscoveryWarning>(),
        Skipped: Array.Empty<DiscoverySkipped>(),
        Pairing: new DiscoveryPairingSummary(1, 1, 0));

    [Fact]
    public void Build_NoTemplate_UsesDefaults_MapsSourcesWithMsfPath()
    {
        ConversionConfig cfg = ConfigFromDiscovery.Build(Discovery(), null);
        OutputGroupConfig g = Assert.Single(cfg.Outputs);
        Assert.Equal("profile", g.Name);                 // derived from Root directory name
        Assert.Equal(JunkHandlingMode.Off, cfg.JunkHandling);
        Assert.False(cfg.DropExpunged);
        Assert.Equal(2, g.Sources.Count);
        Assert.Equal("/p/Inbox.msf", g.Sources[0].MsfPath);
        Assert.Null(g.Sources[1].MsfPath);
        Assert.Equal(new List<string> { "Local Folders", "Inbox" }, g.Sources[0].TargetFolderPath);
        Assert.Equal("/data/tb/profile", cfg.ProfilePath);   // == discovery.Root
    }

    [Fact]
    public void Build_WithTemplateProfilePath_DiscoveryRootWins()
    {
        var template = new ConversionConfig { ProfilePath = "/some/other/place" };
        ConversionConfig cfg = ConfigFromDiscovery.Build(Discovery(), template);
        Assert.Equal("/data/tb/profile", cfg.ProfilePath);   // discovery.Root, not the template value
    }

    [Fact]
    public void Build_WithTemplate_CopiesOptions_DiscardsTemplateSources()
    {
        var template = new ConversionConfig
        {
            JunkHandling = JunkHandlingMode.Category,
            DropExpunged = true,
            Outputs =
            {
                new OutputGroupConfig
                {
                    Name = "MyArchive", MaxSizeMB = 1234, IncludeEmptyFolders = false,
                    FolderMapping = FolderMappingMode.Flatten,
                    Sources = { new SourceConfig { Path = "ignored", Type = "mbox" } },
                },
            },
        };
        ConversionConfig cfg = ConfigFromDiscovery.Build(Discovery(), template);
        OutputGroupConfig g = Assert.Single(cfg.Outputs);
        Assert.Equal("MyArchive", g.Name);
        Assert.Equal(1234, g.MaxSizeMB);
        Assert.False(g.IncludeEmptyFolders);
        Assert.Equal(JunkHandlingMode.Category, cfg.JunkHandling);
        Assert.True(cfg.DropExpunged);
        Assert.Equal(2, g.Sources.Count);               // from discovery, not the template's 1
        Assert.Equal("/p/Inbox", g.Sources[0].Path);
    }

    /// <summary>Every option, also one that somebody adds later. A forgotten one was ignored without a word: keepOriginals.</summary>
    [Fact]
    public void Build_WithTemplate_ForgetsNoOption()
    {
        var template = new ConversionConfig { Outputs = { new OutputGroupConfig() } };
        ConversionConfig plain = new() { Outputs = { new OutputGroupConfig() } };
        var changed = new List<(System.Reflection.PropertyInfo Option, bool Group)>();
        void Change(object target, bool group)
        {
            foreach (var option in target.GetType().GetProperties().Where(p => p.Name is not ("Outputs" or "ProfilePath" or "Sources" or "Contacts" or "Calendars")))   // discovery has these
            {
                Type type = Nullable.GetUnderlyingType(option.PropertyType) ?? option.PropertyType;
                object? value = type == typeof(bool) ? !(bool)option.GetValue(target)! : type == typeof(string) ? "other" : type == typeof(long) ? 777L
                    : type.IsEnum ? Enum.GetValues(type).Cast<object>().First(v => !v.Equals(option.GetValue(target))) : null;
                Assert.True(value is not null, $"This test does not know the type of {option.Name}.");
                option.SetValue(target, value);
                changed.Add((option, group));
            }
        }
        Change(template, false); Change(template.Outputs[0], true);
        ConversionConfig cfg = ConfigFromDiscovery.Build(Discovery(), template);
        object On(ConversionConfig c, bool group) => group ? c.Outputs[0] : c;
        Assert.Equal([], changed.Where(c => !Equals(c.Option.GetValue(On(cfg, c.Group)), c.Option.GetValue(On(template, c.Group)))).Select(c => c.Option.Name));
        Assert.All(changed, c => Assert.NotEqual(c.Option.GetValue(On(plain, c.Group)), c.Option.GetValue(On(cfg, c.Group))));
    }

    /// <summary>As with contacts: what the config says about calendars counts, and is not dropped without a word.</summary>
    [Fact]
    public void Build_WithTemplateCalendars_UsesThem()
    {
        var mine = new CalendarSourceConfig { StorePath = "/p/mine.sqlite", CalId = "c", IncludeAppointments = true, AppointmentFolderPath = ["Mine"] };
        CalendarSourceConfig used = Assert.Single(ConfigFromDiscovery.Build(Discovery(), new() { Outputs = { new() { Calendars = { mine } } } }).Outputs[0].Calendars);
        Assert.Equal(("/p/mine.sqlite", "c", "Mine"), (used.StorePath, used.CalId, Assert.Single(used.AppointmentFolderPath!)));
    }

    [Fact]
    public void Build_TemplateWithMultipleOutputGroups_Throws()
    {
        var template = new ConversionConfig
        {
            Outputs = { new OutputGroupConfig { Name = "A" }, new OutputGroupConfig { Name = "B" } },
        };
        Assert.Throws<ConfigValidationException>(() => ConfigFromDiscovery.Build(Discovery(), template));
    }
}
