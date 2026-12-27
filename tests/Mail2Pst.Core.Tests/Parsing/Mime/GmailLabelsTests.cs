// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Models;
using Mail2Pst.Core.Parsing;
using Mail2Pst.Core.Parsing.Mime;
using Xunit;

namespace Mail2Pst.Core.Tests.Parsing.Mime;

public class GmailLabelsTests
{
    private static MailMessage[] Read(params string[] labels) => ReadFile(string.Concat(labels.Select((l, i) =>
        $"From 1@xxx Mon Jan 01 00:00:00 2024\nX-GM-THRID: 1\nX-Gmail-Labels: {l}\nFrom: anna@example.com\nSubject: m{i}\n\nText\n\n")));

    private static MailMessage[] ReadFile(string mbox)
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, mbox);
            return new MboxParser().Parse(path).Select(r => r.Message!).ToArray();
        }
        finally { File.Delete(path); }
    }

    public static TheoryData<string> KnownLanguages => new(GmailLabels.Languages.Where(l => l.Unread is not null).Select(l => l.Code));

    public static TheoryData<string> PartialLanguages => new(GmailLabels.Languages.Where(l => l.Unread is null).Select(l => l.Code));

    [Theory, MemberData(nameof(PartialLanguages))]
    public void MissingUnreadTranslation_StillKeepsStarsAndDrafts(string code)
    {
        var language = GmailLabels.Languages.Single(l => l.Code == code);
        var mails = Read($"{language.Starred.First()},Project", language.Drafts.First());
        Assert.True(mails[0].IsFlagged);
        Assert.Equal(["Project"], mails[0].Categories);
        Assert.True(mails[1].IsDraft);
        Assert.All(mails, m => Assert.Equal((true, ReadStateSource.None, false),
            (m.GmailLanguageUnknown, m.ReadStateSource, m.GmailStateLost)));
    }

    [Fact]
    public void MixedLanguages_WithMissingUnreadTranslation_StayUncertain()
    {
        var mail = Assert.Single(Read("Gester,Konsepte,Inbox,Unread"));
        Assert.True(mail.GmailStateLost);
        Assert.False(mail.IsFlagged || mail.IsDraft);
        Assert.Equal(ReadStateSource.None, mail.ReadStateSource);
    }

    [Theory, MemberData(nameof(KnownLanguages))]
    public void UnreadLabel_InEachLanguage(string code)
    {
        var language = GmailLabels.Languages.Single(l => l.Code == code);
        string starred = language.Starred.First(), draft = language.Drafts.FirstOrDefault() ?? "";
        MailMessage[] mails = Read($"{starred},{draft},{language.Unread}", starred);
        Assert.Equal([false, true], mails.Select(m => m.IsRead));
        Assert.All(mails, m => Assert.Equal((ReadStateSource.Gmail, true, 0), (m.ReadStateSource, m.IsFlagged, m.Categories.Count)));
    }

    [Theory]
    [InlineData("Posteingang,Ungelesen", false)]
    [InlineData("=?UTF-8?Q?Bo=C3=AEte_de_r=C3=A9ception,Non_lus?=", false)]
    [InlineData("Boîte de réception,Suivis", true)]
    [InlineData("Gelen Kutusu,Yıldızlı,Okunmamış", false)]
    public void RealSpelling_IsKnown(string labels, bool read)
    {
        MailMessage mail = Assert.Single(Read(labels));
        Assert.Equal((read, ReadStateSource.Gmail, 0), (mail.IsRead, mail.ReadStateSource, mail.Categories.Count));
    }

    [Fact]
    public void FrenchTakeout_ArchivedSentPair_IsNotTwoUserCategories()
    {
        // https://github.com/rustmailer/bichon/issues/358
        var mails = Read("=?UTF-8?Q?Archiv=C3=A9s,Envoy=C3=A9?=", "Non lus,Projet");
        Assert.Empty(mails[0].Categories);
        Assert.Equal(["Projet"], mails[1].Categories);
        Assert.Equal([true, false], mails.Select(m => m.IsRead));
        Assert.All(mails, m => Assert.Equal(ReadStateSource.Gmail, m.ReadStateSource));
    }

    /// <summary>Fields of real exports. Where they stand is written beside the table in GmailLabels.</summary>
    [Theory]
    [InlineData("=?UTF-8?Q?Messages_archiv=C3=A9s,Messages_envoy=C3=A9s,Important?=")]
    [InlineData("=?UTF-8?Q?Messages_archiv=C3=A9s,Ouvert,Cat=C3=A9gorie=C2=A0:_E-mails_?=\n =?UTF-8?Q?personnels?=")]
    [InlineData("=?UTF-8?Q?Arkiverat,Viktigt,=C3=96ppnat,Kategorin_Pe?=\n =?UTF-8?Q?rsonligt?=")]
    [InlineData("=?UTF-8?Q?=C3=85pnet,Kategori:_Reklame?=")]
    [InlineData("받은편지함,중요편지함,마지막으로 연 시간,개인정보 카테고리")]
    [InlineData("보관메일함,보낸편지함,마지막으로 연 시간")]
    [InlineData("Caixa de entrada,Aberto,Categoria: atualizações,Categoria: promoções,Categoria: pessoal,Enviado,Arquivada")]
    [InlineData("Posteingang,Geöffnet,Archiviert,Kategorie: \"Neuigkeiten\",Kategorie: \"Persönlich\"")]
    [InlineData("Posta in arrivo,Archiviata,Aperto")]
    [InlineData("Recibidos,Abierto,Archivado")]
    public void NamesOfGmailItself_AreNoCategories(string labels)
    {
        MailMessage mail = Assert.Single(Read(labels));
        Assert.Empty(mail.Categories);
        Assert.False(mail.GmailLabelsUnverified);
        Assert.False(mail.GmailLanguageUnknown);
    }

    // One mailbox, exported in English and in French: github.com/suiteterritoriale/messages, src/backend/core/tests/resources.
    [Fact]
    public void FrenchFavourite_IsAStar()
    {
        MailMessage[] mails = Read("Boîte de réception,Ouvert,Favoris,École", "Boîte de réception,Non lus");
        Assert.Equal([true, false], mails.Select(m => m.IsFlagged));
        Assert.Equal(["École"], mails[0].Categories);
    }

    [Theory]
    [InlineData("Inbox,Unread,Category Review", "Category Review")]
    [InlineData("Inbox,Unread,Category Finance", "Category Finance")]
    [InlineData("Indbakke,Ulæste,Kategori: Projekt", "Kategori: Projekt")]
    [InlineData("Indbakke,Ulæste,Kategori: Sociale medier", "Kategori: Sociale medier")]       // probably Gmail's, but nobody has seen it in an export
    [InlineData("Posteingang,Ungelesen,Kategorie: \"Projekt\"", "Kategorie: \"Projekt\"")]
    public void CategoryThatIsNotKnown_IsKeptAndReported(string labels, string category)
    {
        MailMessage mail = Assert.Single(Read(labels));
        Assert.Equal([category], mail.Categories);
        Assert.Equal((false, ReadStateSource.Gmail, true), (mail.IsRead, mail.ReadStateSource, mail.GmailLabelsUnverified));
    }

    [Fact]
    public void KnownCategoriesAndOwnLabels_NeedNoReport() =>
        Assert.False(Assert.Single(Read("Inbox,Unread,Category Personal,Category Forums,Work")).GmailLabelsUnverified);

    [Theory]
    [InlineData("Category Review,Category Finance")]
    [InlineData("Kategori: Projekt,Kategori: Reise")]
    public void PrefixAlone_DoesNotDecideTheLanguage(string labels)
    {
        MailMessage mail = Assert.Single(Read(labels));
        Assert.Equal(labels.Split(','), mail.Categories);
        Assert.Equal((true, ReadStateSource.None), (mail.GmailLanguageUnknown, mail.ReadStateSource));
    }

    [Theory]
    [InlineData("Spam,Important,Projekt")]
    [InlineData("Posteingang,Markiert,Boîte de réception,Suivis")]
    public void UnknownLanguage_KeepsEveryLabel(string labels)
    {
        MailMessage mail = Assert.Single(Read(labels));
        Assert.Equal(labels.Split(','), mail.Categories);
        Assert.True(mail.GmailLabelsUnverified);
    }

    // Gmail has changed its words over the years: Messages envoyés became Envoyé.
    [Fact]
    public void AnotherWordForUnread_IsNotTakenForRead()
    {
        MailMessage[] mails = Read("Indbakke,Ulæst", "Indbakke,Stjernemarkeret");
        Assert.All(mails, m => Assert.Equal(ReadStateSource.None, m.ReadStateSource));
        Assert.Equal(["Ulæst"], mails[0].Categories);
    }

    [Theory]
    [InlineData("Inbox,Unread,Say \"hi\" twice", "Say \"hi\" twice", false)]
    [InlineData("Inbox,Unread,\"Say \"\"hi\"\", twice\"", "Say \"hi\", twice", false)]
    [InlineData("Inbox,Unread,\"Hi\" you", "\"Hi\" you", false)]
    [InlineData("Inbox,Unread,\"Hi, you", "\"Hi| you", false)]
    [InlineData("Inbox,Unread,\"Hi\"", "Hi", true)]                         // with or without quotes, nobody can say
    public void DoubledQuotes_AreKept(string labels, string categories, bool unverified)
    {
        MailMessage mail = Assert.Single(Read(labels));
        Assert.Equal(categories.Split('|').Select(c => c.Trim()).Order(), mail.Categories.Order());
        Assert.Equal(unverified, mail.GmailLabelsUnverified);
    }

    [Fact]
    public void LowercaseField_IsRead()
    {
        MailMessage[] mails = ReadFile("From a\nx-gmail-labels: Ungelesen\nFrom: anna@example.com\n\nx\n\nFrom b\nX-GMAIL-LABELS: Posteingang\nFrom: anna@example.com\n\nx\n");
        Assert.Equal([false, true], mails.Select(m => m.IsRead));
        Assert.All(mails, m => Assert.Equal(ReadStateSource.Gmail, m.ReadStateSource));
    }

    [Fact]
    public void MailWithOnlyCarriageReturns_IsRead()
    {
        string mail = "From 1@xxx Mon Jan 01 00:00:00 2024\nX-Gmail-Labels: {0}\nFrom: anna@example.com\n\nText\n\n";
        MailMessage[] mails = ReadFile((string.Format(mail, "Ungelesen") + string.Format(mail, "Posteingang")).Replace('\n', '\r'));
        Assert.Equal([false, true], mails.Select(m => m.IsRead));
        Assert.All(mails, m => Assert.Equal(ReadStateSource.Gmail, m.ReadStateSource));
    }

    [Fact]
    public void FrenchWordsInEnglishMailbox_StayUserCategories()
    {
        var mail = Assert.Single(Read("Inbox,Unread,Archivés"));
        Assert.Equal(["Archivés"], mail.Categories);
    }

    [Fact]
    public void OwnLabelNamedLikeAnotherLanguage_IsNoState()
    {
        MailMessage[] mails = Read("Indbakke,Unread", "Indbakke,Ulæste");
        Assert.Equal([true, false], mails.Select(m => m.IsRead));
        Assert.Equal(["Unread"], mails[0].Categories);
        Assert.Empty(mails[1].Categories);
    }

    [Theory]
    [InlineData("Unread,Work")]                          // one known label is not enough
    [InlineData("Spam,Important")]                       // several languages have these
    [InlineData("Posteingang,Markiert,Boîte de réception,Suivis")]
    [InlineData("Belum dibaca")]
    [InlineData("Posteingang,Markiert,Nicht gelesen")]   // our name for unread is not in the file, and this may be the real one
    [InlineData("Peti masuk,Mel dihantar,Kerja")]
    public void OneKnownLabel_IsNotEnough(string labels)
    {
        MailMessage mail = Assert.Single(Read(labels));
        Assert.Equal((true, ReadStateSource.None), (mail.GmailLanguageUnknown, mail.ReadStateSource));
    }

    // An unread mail would show a label that we do not know.
    [Fact]
    public void OnlyKnownLabels_ProveThatAllMailWasRead() => Assert.Equal([(true, ReadStateSource.Gmail), (true, ReadStateSource.Gmail)],
        Read("Posteingang,Markiert", "Gesendet").Select(m => (m.IsRead, m.ReadStateSource)));

    [Fact]
    public void WholeFile_SaysWhichLanguage()
    {
        MailMessage[] mails = Read("Ungelesen", "Arbeit", "Posteingang,Arbeit");
        Assert.Equal([false, true, true], mails.Select(m => m.IsRead));
        Assert.Equal(["Arbeit"], mails[2].Categories);
    }

    [Fact]
    public void StarredLabel_IsAFlag() => Assert.Equal([true, false], Read("Inbox,Starred", "Inbox,Sent").Select(m => m.IsFlagged));

    [Fact]
    public void DraftLabel_IsADraft() => Assert.Equal([true, false], Read("Drafts,Opened", "Inbox,Sent").Select(m => m.IsDraft));

    [Fact]
    public void OwnLabel_IsACategory() =>
        Assert.Equal(["Work", "Clients/Acme", "a, b"], Assert.Single(Read("Inbox,Opened,Work,\"a, b\",Category Promotions,Clients/Acme")).Categories.OrderByDescending(c => c, System.StringComparer.Ordinal).OrderBy(c => c == "a, b"));

    [Fact]
    public void LabelsInTheText_DoNotCount()
    {
        MailMessage mail = Assert.Single(ReadFile("From 1@xxx Mon Jan 01 00:00:00 2024\nX-Gmail-Labels: Unread\nFrom: anna@example.com\n\nText\n\nFrom: x\nX-Gmail-Labels: Inbox,Starred\n\nx\n"));
        Assert.True(mail.GmailLanguageUnknown);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Labels_AreFoundWhereverTheyStand(string end)
    {
        const int part = 8 * 1024;
        string first = "From a\nX-Gmail-Labels: Posteingang\n\n".Replace("\n", end), second = "\nFrom b\nX-Gmail-Labels:\n Ungelesen\n\nx\n".Replace("\n", end);
        for (int gap = 0; gap < 3 * part; gap += 7)
        {
            byte[] file = Encoding.ASCII.GetBytes(first + new string('x', gap + 64 * 1024 - 40) + second);
            Assert.Equal("de", GmailLabels.LanguageOf(new MemoryStream(file), part).Language?.Code);
        }
    }

    // ---- when the file does not prove enough ----

    /// <summary>The first mail is unread. We may not know that, but we may not say that it was read.</summary>
    [Theory]
    [InlineData("Beérkezett üzenetek,Olvasatlan|Spam|Beérkezett üzenetek,Chat")]
    [InlineData("Inbox,Ongelezen|Archived|Important")]
    [InlineData("Inbox,Ongelezen|Archived|Important,Unread")]
    [InlineData("Кіріс,Оқылмаған|Spam|Кіріс,Archived")]
    [InlineData("Inbox,\"Old,Unread,Size 5\"|Inbox,Unread")]            // quotes around the whole, or part of two names
    [InlineData("Inbox,UNREAD|Inbox,Opened")]
    public void UnreadMail_IsNotTakenForRead(string file)
    {
        MailMessage mail = Read(file.Split('|'))[0];
        Assert.Equal((ReadStateSource.None, true), (mail.ReadStateSource, mail.GmailLanguageUnknown));
    }

    [Fact]
    public void LabelsOfTheUser_AreKeptWhenAnotherLanguageIsPossible()
    {
        MailMessage[] mails = Read("Inbox,Ongelezen", "Archived", "Important");
        Assert.Equal(["Archived", "Important"], mails.Skip(1).SelectMany(m => m.Categories));
        Assert.All(mails, m => Assert.True(m.GmailLabelsUnverified));
    }

    public static TheoryData<string> HardToFind => new()
    {
        "\uFEFFFrom a\nX-Gmail-Labels: Nicht gelesen,Posteingang\nFrom: a@example.com\n\nx\n\n",
        "From a\nX-Gmail-Labels : Nicht gelesen,Posteingang\nFrom: a@example.com\n\nx\n\n",
        "From a\n" + string.Concat(Enumerable.Range(0, 1200).Select(i => $"X-Long-{i}: {new string('x', 56)}\n")) + "X-Gmail-Labels: Nicht gelesen,Posteingang\nFrom: a@example.com\n\nx\n\n",
    };

    [Theory, MemberData(nameof(HardToFind))]
    public void LabelThatTheSearchMissed_ProvesNothing(string first)
    {
        MailMessage[] mails = ReadFile(first + "From b\nX-Gmail-Labels: Posteingang\nFrom: a@example.com\n\nx\n\nFrom c\nX-Gmail-Labels: Gesendet\nFrom: a@example.com\n\nx\n");
        Assert.Equal((ReadStateSource.None, true), (mails[0].ReadStateSource, mails[0].GmailLanguageUnknown));
    }

    [Fact]
    public void LabelOutsideTheFile_ProvesNothing()
    {
        GmailLabels.Found file = GmailLabels.LanguageOf(["Posteingang", "Gesendet"]);
        Assert.False(GmailLabels.Parse("Posteingang", file).Unread);
        Assert.Null(GmailLabels.Parse("Posteingang,Nicht gelesen", file).Unread);
    }

    // Gmail uses one word for one thing in an export. The other one is a label of the user, and nobody can say which.
    [Theory]
    [InlineData("Boîte de réception,Non lus,Favoris|Boîte de réception,Suivis", "Favoris")]
    [InlineData("Inbox,Unread,Draft|Drafts", "Draft")]
    [InlineData("Inbox,Unread,Bin|Trash", "Bin")]
    [InlineData("Inbox,Unread,Sent Mail|Sent", "Sent Mail")]
    [InlineData("Boîte de réception,Non lus,Envoyé|Messages envoyés", "Envoyé")]
    [InlineData("Caixa de entrada,Não lidas,Enviado|E-mails enviados", "Enviado")]
    [InlineData("받은편지함,읽지 않음,중요|중요편지함", "중요")]
    public void TwoWordsForTheSame_AreKeptAndReported(string file, string label)
    {
        MailMessage[] mails = Read(file.Split('|'));
        Assert.Equal([label], mails[0].Categories);
        Assert.False(mails[0].IsFlagged || mails[0].IsDraft || mails[0].IsRead);
        Assert.All(mails, m => Assert.True(m.GmailLabelsUnverified));
    }

    [Fact]
    public void TwoWordsForAStar_AreReportedAsLost()
    {
        MailMessage[] mails = Read("Boîte de réception,Non lus,Favoris", "Boîte de réception,Suivis", "Boîte de réception");
        Assert.Equal([true, true, false], mails.Select(m => m.GmailStateLost));
    }

    [Fact]
    public void AnotherSpelling_IsALabelOfTheUser()
    {
        MailMessage mail = Assert.Single(Read("Inbox,Unread,archived,OPENED,chat,draft,starred"));
        Assert.Equal(["archived", "OPENED", "chat", "draft", "starred"], mail.Categories);
        Assert.False(mail.IsFlagged || mail.IsDraft || mail.IsRead || mail.GmailLabelsUnverified);
    }

    // For many languages nobody has seen an export, or not every name in it.
    [Theory]
    [InlineData("Indbakke,Ulæste,Åbnet", true)]
    [InlineData("Inbox,Ongelezen,Verzonden berichten,Geopend", true)]
    [InlineData("Posteingang,Ungelesen,wichtig", false)]               // Gmail writes Wichtig
    [InlineData("Posteingang,Ungelesen,Arbeit", false)]
    [InlineData("Indbakke,Ulæste,Kunder/Hansen", false)]                // Gmail's own names have no slash
    [InlineData("Inbox,Unread,IMAP_$Forwarded", true)]                  // from a mail program, not from the user
    public void LabelThatMayBeGmails_IsReported(string labels, bool reported) =>
        Assert.Equal(reported, Assert.Single(Read(labels)).GmailLabelsUnverified);

    // The words of Brazil and Portugal, and of France and Canada, differ in a few names only.
    [Theory]
    [InlineData("Caixa de entrada,Aberto,Arquivada,Não lidas|Caixote do lixo,Correio enviado")]
    [InlineData("Boîte de réception,Ouvert,Non lus|Pourriel")]
    public void CloseVariants_AreOneLanguage(string file)
    {
        MailMessage[] mails = Read(file.Split('|'));
        Assert.Equal([false, true], mails.Select(m => m.IsRead));
        Assert.All(mails, m => Assert.Equal((ReadStateSource.Gmail, 0), (m.ReadStateSource, m.Categories.Count)));
    }

    [Theory]
    [InlineData("Inbox,Unread,\"\"")]
    [InlineData("Inbox,\"Unread\"")]
    public void QuotesThatChangeNothing_NeedNoReport(string labels)
    {
        MailMessage mail = Assert.Single(Read(labels));
        Assert.Equal((false, false, 0), (mail.IsRead, mail.GmailLabelsUnverified, mail.Categories.Count));
    }

    [Fact]
    public void ManyLabels_TakeNoTime()
    {
        string labels = string.Join(",", Enumerable.Range(0, 200_000).Select(i => "l" + i));
        var time = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(200_000, GmailLabels.Split(labels).Count);
        Assert.True(time.Elapsed.TotalSeconds < 5, time.Elapsed.ToString());          // 40 s with a list
    }
}
