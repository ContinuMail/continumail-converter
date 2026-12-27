// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Reporting;

namespace Mail2Pst.Core.Contacts;

/// <summary>
/// Lists in lists. Thunderbird has no field for them: when it writes to a list, it takes a member for another list when their
/// names are alike and the address of the member is the description of the list, or its name again without one. Letter case
/// does not count (ResolveMailList in nsMsgCompose.cpp). It goes by what the cards say now, and so does this, whoever made the card.
/// </summary>
internal static class ListLinks
{
    /// <param name="Path">Of its file. A book can be in the plan twice.</param>
    /// <param name="Output">The PST that it goes to.</param>
    internal sealed record Book(string Path, int Output, IReadOnlyList<ContactRecord> Contacts, IReadOnlyList<ContactGroup> Groups);

    private static (string, string) Key((string Name, string Address) of) => (of.Name.ToUpperInvariant(), of.Address.ToUpperInvariant());

    /// <summary>Finds the lists that members stand for.</summary>
    /// <param name="report">Gets the book, a code, a text and the origin, once for each card.</param>
    /// <returns>Cards of the export that are no contacts, because they only link a list.</returns>
    internal static HashSet<ContactRecord> Resolve(IReadOnlyList<Book> books, Action<Book, string, string, IssueOrigin> report)
    {
        var lists = books.SelectMany(b => b.Groups.Where(g => g.AsList is not null).Select(g => (Book: b, Group: g))).ToLookup(l => Key(l.Group.AsList!.Value));
        var only = new HashSet<ContactRecord>(ReferenceEqualityComparer.Instance);
        foreach (Book book in books)
        {
            var members = book.Groups.SelectMany(g => g.Members).ToHashSet<ContactRecord>(ReferenceEqualityComparer.Instance);
            foreach (ContactRecord card in book.Contacts.Union(members, ReferenceEqualityComparer.Instance).Cast<ContactRecord>())
            {
                if (card.AsMember is not { } says) continue;
                // The user never had such a contact. It is one only when the user put something into it, such as the address of a person.
                bool bare = card.IsLink || card.IsBareLink && !says.Address.Contains('@');
                var found = lists[Key(says)].ToList();
                if (found.Count == 0)
                {
                    if (bare) only.Add(card);
                    if (card.WasLink && (!card.IsLink || members.Contains(card))) report(book, "group-link-broken", "a card that stood for a mailing list in another one has the name and the description of none of the converted lists, because one of them was changed in Thunderbird or left out. Its name and address stay a member of the outer list", IssueOrigin.Notice);
                    continue;
                }
                // Which address book comes first in Thunderbird is not known here. In one book it is the first list.
                if (found.Select(f => f.Book.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                {
                    if (bare || card.IsBareLink) only.Add(card);
                    if (card.WasLink || members.Contains(card)) report(book, "group-link-lost", "a mailing list in another one could not be linked, because several address books have a list with its name. The card that stands for it is a member in its place", IssueOrigin.Converter);
                    continue;
                }
                card.Inner = (found.Find(f => ReferenceEquals(f.Book, book)) is { Group: not null } own ? own : found.Find(f => f.Book.Output == book.Output) is { Group: not null } near ? near : found[0]).Group;
                if (bare || card.IsBareLink) only.Add(card);
            }
        }
        return only;
    }
}
