// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using Mail2Pst.Core.Msf;
using Xunit;

namespace Mail2Pst.Core.Tests.Msf;

public class PrefsJsTagResolverTests
{
    private static PrefsJsTagResolver Resolver(params (string key, string name)[] prefs)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, n) in prefs) map[k] = n;
        return new PrefsJsTagResolver(map);
    }

    [Fact]
    public void PrefsOverridesBuiltin()
    {
        var r = Resolver(("$label1", "Critique"));
        Assert.Equal(new[] { "Critique" }, r.Resolve(new[] { "$label1" }));
    }

    [Fact]
    public void BuiltinFallback_WhenPrefsLacksLabel()
    {
        var r = Resolver(); // empty prefs
        Assert.Equal(new[] { "Important" }, r.Resolve(new[] { "$label1" }));
    }

    [Fact]
    public void CustomKey_UsesPrefsName()
    {
        var r = Resolver(("custom", "Client X"));
        Assert.Equal(new[] { "Client X" }, r.Resolve(new[] { "custom" }));
    }

    [Fact]
    public void UnknownKey_PassesThrough()
    {
        var r = Resolver();
        Assert.Equal(new[] { "weirdkey" }, r.Resolve(new[] { "weirdkey" }));
    }

    [Fact]
    public void NonJunk_IsFiltered()
    {
        var r = Resolver(("$label1", "Critique"));
        Assert.Equal(new[] { "Critique" }, r.Resolve(new[] { "NonJunk", "$label1" }));
    }

    [Fact]
    public void Dedupe_PreservesFirstOccurrence_OnCollision()
    {
        // prefs renames $label2 to "Work"; a custom key also named "Work" collides -> first wins, one entry.
        var r = Resolver(("$label2", "Work"), ("dup", "Work"));
        Assert.Equal(new[] { "Work" }, r.Resolve(new[] { "$label2", "dup" }));
    }

    [Fact]
    public void RenamedBuiltin_AndCustom_InOnePass()
    {
        var r = Resolver(("$label1", "Critique"), ("custom", "Client X"));
        Assert.Equal(new[] { "Critique", "Client X" }, r.Resolve(new[] { "$label1", "custom" }));
    }

    /// <summary>The keys that Thunderbird 162 made for these tags. It writes the name in small letters, so the key alone
    /// does not say what the name was, and after a new name the key stays.</summary>
    [Theory]
    [InlineData("ny=20kunde!", "ny kunde!")]
    [InlineData("=e6=97=a5=e6=9c=ac", "日本")]
    [InlineData("a/b", "a/b")]
    [InlineData("kundem=c3=b8de", "kundemøde")]
    [InlineData("x=26y", "x&y")]
    [InlineData("x=3d20y", "x=20y")]
    [InlineData("a=25b=2ac=28d=29e=7bf=7d=3cg=3e=5c=22h", "a%b*c(d)e{f}<g>\\\"h")]
    [InlineData("=f0=9f=8e=89", "🎉")]
    [InlineData("ny=20kunde!_1", "ny kunde!_1")]
    [InlineData("work", "work")]
    // Not made by Thunderbird 162: left as they are.
    [InlineData("a=2", "a=2")]
    [InlineData("a=zz", "a=zz")]
    [InlineData("a=c3", "a=c3")]
    [InlineData("a=41", "a=41")]
    [InlineData("a=2F", "a=2F")]
    [InlineData("a=0ab", "a=0ab")]
    [InlineData("b&apk-", "b&apk-")]
    public void KeyWithoutSettings_IsReadAndInDoubt(string key, string name)
    {
        PrefsJsTagResolver r = Resolver();
        Assert.Equal(new[] { name }, r.Resolve(new[] { key }));
        Assert.Equal(TagDoubt.Unknown, r.DoubtOf(new[] { "$label1", key }));
    }

    [Fact]
    public void NameInTheSettings_IsCertain()
    {
        PrefsJsTagResolver r = Resolver(("ny=20kunde!", "Gammel kunde"), ("$label1", "Vigtig"));
        Assert.Equal(new[] { "Gammel kunde", "Vigtig" }, r.Resolve(new[] { "ny=20kunde!", "$label1" }));
        Assert.Equal(TagDoubt.None, r.DoubtOf(new[] { "ny=20kunde!", "$label1", "cmtag_57ork", "NonJunk" }));
    }

    /// <summary>In another language, or after a new name, Thunderbird shows something else for these.</summary>
    [Fact]
    public void StandardTagWithoutSettings_MayDiffer() => Assert.Equal(TagDoubt.Standard, Resolver().DoubtOf(new[] { "$label2", "cmtag_57ork" }));

    /// <summary>Mail servers and programs set these. Thunderbird shows no tag for them. A tag of the user has small letters.</summary>
    [Fact]
    public void StateOfAServer_IsNoTag()
    {
        string[] keys = { "$NotJunk", "$Forwarded", "$MDNSent", "$phishing", "Redirected", "redirected" };
        Assert.Equal(new[] { "redirected" }, Resolver().Resolve(keys));
        Assert.Equal(new[] { "Mine", "redirected" }, Resolver(("$forwarded", "Mine")).Resolve(keys));
        Assert.Equal(TagDoubt.None, Resolver().DoubtOf(new[] { "$Forwarded" }));
        Assert.True(Resolver().LeavesOut(keys));
        Assert.False(Resolver(("$forwarded", "Mine")).LeavesOut(new[] { "$Forwarded", "NonJunk", "Junk", "a" }));
    }

    /// <summary>The other registered ones (IANA, RFC 9979), and one that some programs write in place of $NotJunk.</summary>
    [Theory]
    [InlineData("$HasAttachment")]
    [InlineData("$HasNoAttachment")]
    [InlineData("$hasnoattachment")]
    [InlineData("$NonJunk")]
    [InlineData("$Important")]
    [InlineData("$MailFlagBit0")]
    [InlineData("$canunsubscribe")]
    [InlineData("$answered")]
    public void RegisteredState_IsNoTag(string key)
    {
        Assert.Empty(Resolver().Resolve(new[] { key }));
        Assert.Equal(TagDoubt.None, Resolver().DoubtOf(new[] { key }));
        Assert.True(Resolver().LeavesOut(new[] { key }));
        Assert.Equal(new[] { "Mine" }, Resolver((key.ToLowerInvariant(), "Mine")).Resolve(new[] { key }));
    }

    /// <summary>Without an index this is the only sign that the mail was junk.</summary>
    [Fact]
    public void Junk_IsKept()
    {
        Assert.Equal(new[] { "Junk" }, Resolver().Resolve(new[] { "Junk" }));
        Assert.Equal(TagDoubt.None, Resolver().DoubtOf(new[] { "Junk" }));
    }
}
