// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Writing;
using Xunit;

namespace Mail2Pst.Core.Tests.Writing;

/// <summary>Outlook shows a text up to the first NUL, so none may reach the PST, and what was there must be told.</summary>
public class NullInItemsTests
{
    private int number;
    private string Next() => $"text {++number}\0 of\\it";

    // Puts a text of its own in every place that a record has for one.
    private object Fill(Type type, int depth = 0)
    {
        object item = type == typeof(UserField) ? new UserField(Next(), Next())
            : type == typeof(CalendarAttachment) ? new CalendarAttachment(CalendarAttachmentKind.InlineBytes, Next(), Next(), [1], Next(), Next())
            : type == typeof(RecurrenceInstanceId) ? new RecurrenceInstanceId(DateTime.UnixEpoch, DateTime.UnixEpoch, Next(), false)
            : type == typeof(ContactPhoto) ? null! : Activator.CreateInstance(type)!;
        if (item is null or UserField or CalendarAttachment or RecurrenceInstanceId) return item!;
        foreach (PropertyInfo p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.Name is "SourceId" or "SourceCardId" or "Members") continue;
            Type t = p.PropertyType;
            if (t == typeof(string) && p.CanWrite) p.SetValue(item, Next());
            else if (t == typeof(string?[]) && p.GetValue(item) is string?[] some) some[0] = Next();
            else if (typeof(IDictionary).IsAssignableFrom(t)) ((IDictionary)p.GetValue(item)!)[0x3A00] = Next();
            else if (t.IsGenericType && t != typeof(byte[]) && typeof(IEnumerable).IsAssignableFrom(t) && t.GetGenericArguments() is [var one] && (one == typeof(string) || one.Namespace == type.Namespace && one.IsClass))
            {
                Array values = Array.CreateInstance(one, 2);
                for (int i = 0; i < 2; i++) values.SetValue(one == typeof(string) ? Next() : Fill(one, depth + 1), i);
                object list = t.IsInterface ? values : Activator.CreateInstance(t, values)!;
                if (p.CanWrite) p.SetValue(item, list); else foreach (object v in values) ((IList)p.GetValue(item)!).Add(v);
            }
            else if (depth < 3 && p.CanWrite && t.IsClass && t.Namespace == type.Namespace && t != typeof(ContactPhoto)) p.SetValue(item, Fill(t, depth + 1));
        }
        return item;
    }

    private static IEnumerable<string> Texts(object? item) => item switch
    {
        null or byte[] => [],
        string text => [text],
        IDictionary map => map.Values.Cast<object>().SelectMany(Texts),
        IEnumerable list => list.Cast<object?>().SelectMany(Texts),
        _ when item.GetType().Namespace == typeof(ContactRecord).Namespace && item.GetType().IsClass =>
            item.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0 && p.Name != "Members").SelectMany(p => Texts(p.GetValue(item))),
        _ => [],
    };

    [Theory]
    [InlineData(typeof(ContactRecord), 40)]
    [InlineData(typeof(ContactGroup), 5)]
    [InlineData(typeof(TaskRecord), 12)]
    [InlineData(typeof(AppointmentRecord), 40)]
    public void Every_text_goes_without_them_and_stands_in_a_field_as_it_was(Type type, int atLeast)
    {
        object item = Fill(type);
        var before = Texts(item).Where(t => t.Contains('\0')).ToHashSet();
        Assert.InRange(number, atLeast, 1000);
        Assert.Equal(number, before.Count);       // each of them was really put in

        Assert.True(NullInItems.TakeOut(item));

        Assert.DoesNotContain(Texts(item), t => t.Contains('\0'));
        var fields = ((IEnumerable<UserField>)type.GetProperty("UserFields")!.GetValue(item)!).Where(f => f.Name == NullInItems.FieldName)
            .Select(f => f.Value.Replace("\\\\", "\u0001").Replace("\\0", "\0").Replace("\u0001", "\\")).ToHashSet();
        Assert.Equal(before.Order(StringComparer.Ordinal), fields.Order(StringComparer.Ordinal));
        Assert.All(before, t => Assert.Contains(t.Replace("\0", ""), Texts(item)));
    }

    [Fact]
    public void An_item_without_them_stays_as_it_is()
    {
        var item = new AppointmentRecord { Subject = "A\\0", Categories = ["x"] };
        Assert.False(NullInItems.TakeOut(item));
        Assert.Equal(("A\\0", 0), (item.Subject, item.UserFields.Count));
    }
}
