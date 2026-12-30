// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Msf;
using Mail2Pst.Core.Reverse;
using Xunit;

namespace Mail2Pst.Core.Tests.Reverse;

public sealed class TagTableTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("m2p-tags-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private static string? Name(string key, params (string Key, string Name)[] prefs) =>
        new PrefsJsTagResolver(prefs.ToDictionary(p => p.Key, p => p.Name)).Resolve([key]).SingleOrDefault();

    private string FileWith(string json)
    {
        string path = Path.Combine(_dir, TagTable.FileName);
        File.WriteAllText(path, json);
        return path;
    }

    [Fact]
    public void EveryName_GetsItsOwnKey()
    {
        var table = new TagTable();
        string[] names = ["Kundemøde", "Important", "Work", "work", "A/B", "A-B", "東京"];
        string[] keys = names.Select(n => table.KeyFor(n)!).ToArray();      // the list below has no missing key
        Assert.Equal(7, keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(["cmtag_4bundem_c3_b8de", "cmtag_49mportant", "cmtag_57ork", "cmtag_77ork", "cmtag_41_2f_42", "cmtag_41_2d_42", "cmtag_e6_9d_b1_e4_ba_ac"], keys);
        Assert.Equal(names, keys.Select(k => Name(k)));
        Assert.Equal(keys, names.Select(table.KeyFor));      // the same name always has the same key
        Assert.Equal(names, table.Entries.Select(e => e.Name));
    }

    [Theory]
    [InlineData("cm_41")]
    [InlineData("CMX")]
    [InlineData("cmx")]
    [InlineData("cmtag_41")]
    [InlineData("$label1")]
    [InlineData("NonJunk")]     // Thunderbird uses this word for itself
    [InlineData("two words")]
    [InlineData("a_b")]
    // The user can have another tag under these keys: "urgent" that is shown as "Mine", or $label1 with a new name.
    [InlineData("urgent")]
    [InlineData("Important")]
    public void EveryName_IsEncoded(string name)
    {
        string key = new TagTable().KeyFor(name)!;
        Assert.StartsWith("cmtag", key);
        Assert.Matches("^[a-z0-9_]+$", key);
        Assert.Equal(name, Name(key));
    }

    [Fact]
    public void NamesThatDifferInCase_KeepTheirNamesWithoutTheTable()
    {
        var table = new TagTable();
        string[] keys = new[] { "Home", "home", "HOME" }.Select(n => table.KeyFor(n)!).ToArray();      // the list below has no missing key
        Assert.Equal(["cmtag_48ome", "cmtag_68ome", "cmtag_48_4f_4d_45"], keys);
        Assert.Equal(["Home", "home", "HOME"], keys.Select(k => Name(k)));
    }

    // Thunderbird makes keys of its own from the names of tags. They are not ours to read.
    [Theory]
    [InlineData("cm_42")]
    [InlineData("cmore")]
    [InlineData("cmtag")]
    [InlineData("cmtags")]
    [InlineData("cmtag_")]
    [InlineData("cmtag_4")]
    [InlineData("cmtag_4B")]       // never written with capitals
    [InlineData("cmtag_61b_63")]   // letters are encoded only when nothing else is, and then only the first
    [InlineData("cmtag_ff")]       // not UTF-8
    [InlineData("cmtag_c0_af")]
    public void KeyThatIsNotOurs_StaysAsItIs(string key) => Assert.Equal(key, Name(key));

    [Fact]
    public void NameThatIsNoText_HasNoKey()
    {
        Assert.Null(new TagTable().KeyFor(""));
        Assert.Null(new TagTable().KeyFor(new string('\ud800', 1)));
    }

    [Fact]
    public void Table_IsReadAsItWasWritten()
    {
        var table = new TagTable();
        foreach (string name in new[] { "Work", "Kundemøde", "Home" }) table.KeyFor(name);
        table.Colour(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["kundemøde"] = 8, ["Unused"] = 2 });
        string path = Path.Combine(_dir, TagTable.FileName);
        table.Write(path);
        TagTable read = TagTable.Read(path)!;
        Assert.Equal([new("cmtag_57ork", "Work", null), new("cmtag_4bundem_c3_b8de", "Kundemøde", 8), new("cmtag_48ome", "Home", null)], read.Entries);
        Assert.Contains("\"color\": \"#3267b8\"", File.ReadAllText(path));
    }

    [Fact]
    public void RenamedCategory_ExportsTheNewName()
    {
        string key = new TagTable().KeyFor("Kundemøde")!;
        Assert.Equal("Kunder", Name(key, (key, "Kunder")));
        Assert.Equal("Vigtig", Name("$label1", ("$label1", "Vigtig")));
        Assert.Equal("Hjem", Name("Home", ("home", "Hjem")));      // the setting has small letters
    }

    [Theory]
    [InlineData("""{"schemaVersion":1,"tags":[{"key":"cmtag_4b","name":"Other"}]}""", "cmtag_4b", "K")]
    [InlineData("""{"schemaVersion":1,"tags":[{"key":"$label1","name":"Other"}]}""", "$label1", "Important")]
    [InlineData("""{"schemaVersion":1,"tags":[{"key":"home","name":"Other"}]}""", "home", "home")]
    [InlineData("""{"schemaVersion":1,"tags":[],"more":2}""", "home", "home")]
    public void TableThatDisagrees_DoesNotCount(string json, string key, string name) =>
        Assert.All(Assert.IsType<TagTable>(TagTable.Read(FileWith(json))).Entries, e => Assert.Equal((key, name), (e.Key, e.Name)));

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"schemaVersion":2,"tags":[]}""")]
    [InlineData("""{"schemaVersion":"1","tags":[]}""")]
    [InlineData("""{"tags":[]}""")]
    [InlineData("""{"schemaVersion":1}""")]
    [InlineData("""{"schemaVersion":1,"tags":[1]}""")]
    [InlineData("""{"schemaVersion":1,"tags":[{"key":"a"}]}""")]
    [InlineData("""{"schemaVersion":1,"tags":[{"key":"a","name":"A","color":"red"}]}""")]
    [InlineData("""{"schemaVersion":1,"tags":[{"key":"a","name":"A"},{"key":"a","name":"a"}]}""")]
    [InlineData("""{"schemaVersion":1,"tags":[{"key":"a","name":"A"},{"key":"A","name":"a"}]}""")]
    [InlineData("""{"schemaVersion":1,"tags":[{"key":"a","name":"\ud800"}]}""")]
    public void DamagedTable_IsNotRead(string json) => Assert.Null(TagTable.Read(FileWith(json)));
}
