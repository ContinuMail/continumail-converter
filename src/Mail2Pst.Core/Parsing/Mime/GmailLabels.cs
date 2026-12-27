// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Mail2Pst.Core.Parsing.Mbox;
using MimeKit;

namespace Mail2Pst.Core.Parsing.Mime;

/// <summary>What the labels of one mail say. <see cref="Unread"/> is null when they do not say it for certain.</summary>
internal sealed record GmailState(bool? Unread, bool Starred, bool Draft, IReadOnlyList<string> Labels, bool LanguageKnown)
{
    /// <summary>A label of an unknown language is a star or a draft somewhere, and was not used.</summary>
    internal bool StarLost { get; init; }
    internal bool DraftLost { get; init; }
    /// <summary>One of <see cref="Labels"/> can be a name of Gmail itself.</summary>
    internal bool Unverified { get; init; }
}

/// <summary>
/// Reads the <c>X-Gmail-Labels</c> field of Google Takeout. Gmail writes its own labels in the language of the
/// account, beside those of the user, and nothing says which language it is. All labels of a file together do.
/// </summary>
internal static class GmailLabels
{
    internal const string Field = "X-Gmail-Labels";
    internal const string History = "X-ContinuMail-Historical-Gmail-Labels";
    internal static string Stamp(string labels) => System.Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(labels)));

    // Unread, starred and important: Google's list of search words, https://support.google.com/mail/answer/7190?hl=<language>
    // The other names: labellang.py of Got Your Back, https://github.com/GAM-team/got-your-back (Apache License 2.0).
    // Both read on 2026-12-23. Its Hungarian names are those of Lithuanian and were left out.
    // language | certain | unread | starred | drafts | other labels of Gmail | how the name of a category begins or, after *, ends
    // + every name was seen in exports, also those for opened and for archived
    // ? exports can have names that are not here
    // - no unread spelling established for this language, and the same
    // = between two names for the same. An export has one of them, so another one beside it is a label of the user
    // The variants of French, Portuguese, Spanish and traditional Chinese have the same words for unread, stars and drafts, so each is one row.
    // Google's help has no list of the names in an export. Names that differ from the two sources above, and all names of
    // categories, for opened and for archived, come from
    // fields of exports:
    //   fr     https://github.com/rustmailer/bichon/issues/358 (2026), https://github.com/GAM-team/got-your-back/issues/228 (2019: other
    //          words) and the test mails of https://github.com/suiteterritoriale/messages (one mailbox in English and in French)
    //   no     https://github.com/stalwartlabs/vandelay/issues/7
    //   pt-BR  https://github.com/stalwartlabs/vandelay/issues/50
    //   sv     t/test-mails/multiline-encoded of https://github.com/retupmoca/p6-Email-MIME
    //   da     Ulæste and one category: a test that this project has had since its first version. Its source is not on record
    //   ko     the exercise of https://github.com/znantothelimit/DigitalForensic_Practice
    // programs that people wrote for their own export:
    //   de     gmail/cleanup_gmail.py of https://github.com/jgraber/Python_Scripts; other names of de, es and ca: https://github.com/rgladwell/imap-upload
    //   it     docs/gmail-takeout-viewer.html of https://github.com/GianlucaBevilacqua93/gmail-takeout-viewer
    //   es     the test mails of https://github.com/Angelmmiguel/mailarchive
    // All read on 2026-12-24. Another name is kept as a category.
    private const string Table = """
        af|-||Gester|Konsepte|Inkassie;Gestuurde e-pos;Belangrik;Strooipos;Asblik
        az|-||Ulduzlu|Qaralamalar|Gələnlər;Göndərilənlər;Önəmli;Spam;Zibil qutusu
        id|?|Belum Dibaca|Berbintang|Draf|Penting;Kotak masuk;Surat terkirim;Spam;Tong sampah
        ms|?|Belum dibaca|Dibintangi;Dibintangkan|Draf|Penting;Peti masuk;Mel dihantar;Spam;Sampah
        ca|?|No llegits|Destacats;Missatges destacats|Esborranys|Importants;Safata d’entrada;Enviats;Correu brossa;Paperera;Oberts|Categoria
        cs|?|Nepřečtené|S hvězdičkou|Koncepty|Důležité;Doručená pošta;Odeslaná pošta;Spam;Koš
        cy|-||Serennog|Drafft|Blwch derbyn;Negeseuon a anfonwyd;Pwysig;E-bost sothach;Bin sbwriel
        da|?|Ulæste|Stjernemarkeret;Stjernemarkerede|Kladder|Vigtigt;Indbakke;Sendte mails;Spam;Papirkurv;Kategori: Opdateringer|Kategori:
        de|+|Ungelesen|Markiert|Entwürfe|Wichtig;Posteingang;Gesendet;Spam;Papierkorb;Geöffnet;Archiviert;Kategorie: "Neuigkeiten";Kategorie: "Persönlich"|Kategorie:
        et|?|Lugemata|Tärniga tähistatud;Tärniga|Mustandid|Tähtis=Oluline;Postkast;Saadetud kirjad;Rämpspost;Prügikast
        en|+|Unread|Starred|Drafts;Draft|Inbox;Sent=Sent Mail;Important;Spam;Trash=Bin;Opened;Archived;Chat;Category Personal;Category Social;Category Promotions;Category Updates;Category Forums|Category 
        es|+|No leídos|Destacados|Borradores|Importante=Importantes;Recibidos;Enviados;Spam;Papelera;Abierto;Archivado|Categoría:
        eu|-||Izardunak|Zirriborroak|Sarrera-ontzia;Bidalitako mezuak;Garrantzitsuak;Spama;Zaborrontzia
        fil|?|Hindi pa nababasa|Naka-star;May-bituin|Mga draft|Mahalaga;Inbox;Naipadalang sulat;Spam;Trash
        fr|+|Non lus|Suivis;Favoris|Brouillons|Important=Importants;Boîte de réception;Messages envoyés=Envoyé;Spam=Pourriel;Corbeille;Archivés=Messages archivés;Ouvert;Catégorie : E-mails personnels|Catégorie
        ga|-||Le réiltín|Dréachtaí|Bosca isteach;Seolta;Tábhachtach;Turscar;Bruscar
        gl|-||Marcado con estrela|Borradores|Caixa de entrada;Correo enviado;Importantes;Spam;Caixa da papeleira
        hr|?|Nepročitano|Sa zvjezdicom|Skice|Važno;Pristigla pošta;Poslana pošta;Neželjena pošta;Otpad
        it|+|Da leggere|Speciali|Bozze|Importanti;Posta in arrivo;Posta inviata;Spam;Cestino;Aperto;Archiviata|Categoria:
        zu|-||Okunenkanyezi|Okungaphelele|Ibhokisi lokungenayo;Imeyili ethunyelwe;Okubalulekile;Ugaxekile;Udoti
        is|-||Stjörnumerkt|Drög|Pósthólf;Sendur póstur;Mikilvægt;Ruslpóstur;Rusl
        sw|-||Zenye nyota|Rasimu|Kikasha;Barua zilizotumwa;Muhimu;Barua taka;Tupio
        lv|?|Nelasīts|Atzīmēts ar zvaigznīti;Ar zvaigznīti|Melnraksti|Svarīgi;Iesūtne;Nosūtne;Mēstules;Miskaste
        lt|?|Neskaityti|Pažymėti žvaigždute|Juodraščiai|Svarbu;Gautieji;Išsiųsti laiškai;Šlamštas;Šiukšliadėžė
        hu|?|Olvasatlan|Csillagozott||Fontos
        no|?|Ulest|Stjernemerket|Utkast|Viktig;Innboks;Sendt e-post;Søppelpost;Papirkurv;Åpnet;Kategori: Reklame|Kategori:
        nl|?|Ongelezen|Met ster|Concepten|Belangrijk;Inbox;Verzonden berichten;Spam;Prullenbak
        pl|?|Nieprzeczytane|Oznaczone gwiazdką|Wersje robocze|Ważne;Odebrane;Wysłane;Spam;Kosz
        pt|+|Não lidas|Com estrela|Rascunhos|Importante;Caixa de entrada;E-mails enviados=Enviado=Correio enviado;Spam;Lixeira=Caixote do lixo;Aberto;Arquivada;Categoria: pessoal;Categoria: atualizações;Categoria: promoções|Categoria:
        ro|?|Necitit|Cu stea;Mesaje importante|Mesaje nefinalizate|Important=Importante;Mesaje primite;Mesaje trimise;Spam;Coș de gunoi
        sk|?|neprečítané|s hviezdičkou|Rozpísané správy|dôležité;Doručené;Odoslané;Spam;Kôš
        sl|?|Neprebrano|Z zvezdico|Osnutki|Pomembno;Prejeto;Poslano;Vsiljena pošta;Smetnjak
        fi|?|Lukematon|Tähdellä merkityt|Luonnokset|Tärkeää;Postilaatikko;Lähetetyt viestit;Roskaposti;Roskakori
        sv|+|Olästa|Stjärnmärkt;Stjärnmärkta|Utkast|Viktigt;Inkorgen;Skickat;Skräppost;Papperskorgen;Öppnat;Arkiverat;Kategorin Personligt|Kategorin 
        vi|?|Chưa đọc|Có gắn dấu sao;Thư gắn dấu sao|Thư nháp|Quan trọng;Hộp thư đến;Thư đã gửi;Spam;Thùng rác
        tr|?|Okunmamış|Yıldızlı|Taslaklar|Önemli;Gelen kutusu=Gelen Kutusu;Gönderilmiş postalar;Spam;Çöp kutusu
        el|?|Μη αναγνωσμένα|Με αστέρι|Πρόχειρα|Σημαντικό=Σημαντικά;Εισερχόμενα;Απεσταλμένα;Ανεπιθύμητα;Κάδος απορριμμάτων
        bg|?|Непрочетени|Със звезда|Чернови|Важни=Важно;Вх. поща;Изпратени;Спам;Кошче
        mn|-||Одтой|Нооргууд|Ирсэн имэйл;Илгээсэн имэйл;Чухал;Спам;Хогийн сав
        ru|?|непрочитанные|помеченные|Черновики|важные=Важное;Входящие;Отправленные;Спам;Корзина
        sr|?|Непрочитано|Са звездицом|Недовршене|Важно;Примљене;Послате;Непожељне;Отпад
        uk|?|непрочитані|із зірочкою|Чернетки|важливі=Важливо;Вхідні;Надіслані;Спам;Кошик
        hy|-||Աստղանշված|Սեւագրեր|Մուտքի արկղ;Ուղարկված;Կարեւոր;Սպամ;Աղբարկղ
        he|-||מסומן בכוכב|טיוטות|דואר נכנס;דואר יוצא;חשוב;ספאם;אשפה
        ur|-||ستارے کے نشان والے|مسودہ س|موصول شدہ پیغامات;بھیجے گئے پیغامات;اہم;سپام;کوڑے کی ٹوکری
        ar|?|غير مقروءة|مميّزة بنجمة;الرسائل المميزة بنجمة|مسودّات|مهمة=مهم;البريد الوارد;بريد مرسل;الرسائل غير المرغوب فيها;المهـملات
        fa|?|خوانده‌نشده|ستاره‌دار|پیش‌نویس‌ها|مهم;صندوق ورودی;نامه‌های فرستاده شده;هرزنامه;حذف‌شده‌ها
        ne|-||ताराङ्कित|ड्राफ्ट|इनबक्स;पठाइएको मेल;महत्त्वपूर्ण;स्प्याम;रद्दी टोकरी
        mr|?|न वाचलेले|तारांकित|मसुदे|महत्त्वाचे;इनबॉक्स;पाठवलेले मेल;स्पॅम;वगळलेले
        hi|?|नहीं पढ़ा गया|स्टार के निशान वाला|अधूरा ईमेल|ज़रूरी=महत्वपूर्ण;इनबॉक्स;भेजी गई मेल;अनचाहा;कूड़ेदान
        bn|-||তারকাচিহ্নিত|ড্রাফ্ট|ইনবক্স;প্রেরিত মেল;গুরুত্বপূর্ণ;স্প্যাম;ট্র্যাশ
        gu|-||તારાંકિત|ડ્રાફ્ટ્સ|ઇનબોકસ;મોકલેલા મેઇલ;મહત્વપૂર્ણ;સ્પામ;ટ્રેશ
        ta|?|படிக்காதவை|நட்சத்திரமிட்டவை;நட்சத்திரமிட்டது|வரைவுகள்|முக்கியமானவை;இன்பாக்ஸ்;அனுப்பிய அஞ்சல்;ஸ்பேம்;நீக்கப்பட்டவை
        te|?|చదవనివి|స్టార్ ఉన్నవి;నక్షత్రం గుర్తుతో|చిత్తుప్రతులు|ముఖ్యమైనవి=ముఖ్యమైన;ఇన్‌‌బాక్స్‌;పంపిన సందేశాలు;స్పామ్;ట్రాష్
        kn|-||ನಕ್ಷತ್ರ ಹಾಕಿದ|ಡ್ರಾಫ್ಟ್‌ಗಳು|ಇನ್‌ಬಾಕ್ಸ್;ಕಳುಹಿಸಿದ ಮೇಲ್;ಪ್ರಮುಖ;ಸ್ಪ್ಯಾಮ್;ಅನುಪಯುಕ್ತ
        ml|-||നക്ഷത്രമിട്ടവ|ഡ്രാഫ്‌റ്റുകൾ‍|ഇൻബോക്സ്;അയച്ച മെയിൽ‍;പ്രധാനപ്പെട്ടവ;സ്പാം;ട്രാഷ്
        si|-||තරු ලකුණු කළ|කටු සටහන්|එන ලිපි;යැවූ ලිපි;වැදගත්;අයාචිත තැපෑල;අපද්‍රව්‍ය
        th|?|ยังไม่อ่าน|ติดดาว|ร่างจดหมาย|สำคัญ;กล่องจดหมาย;จดหมายที่ส่งแล้ว;จดหมายขยะ;ถังขยะ
        lo|-||ຕິດດາວ|ສະບັບຮ່າງ|ອິນບັອກ;ຈົດໝາຍທີ່ສົ່ງແລ້ວ;ສຳຄັນ;ສະແປມ;ຖັງຂີ້ເຫຍື້ອ
        my|-||စတားတပ်ထားသော|မူကြမ်းများ|ဝင်စာ;ထွက်စာ;အရေးကြီး;စပမ်း;အမှိုက်ပုံး
        ka|-||Ვარსკვლავიანი|Მონახაზები|Შემოსულები.;Გაგზავნილები;Მნიშვნელოვანი;Სპამი;Წაშლილები
        am|-||ኮከብ የተደረገባቸው|ረቂቆች|የገቢ መልዕክት ሳጥን;የተላከ ኢሜይል;አስፈላጊ;አይፈለጌ መልዕክት;ጣል
        chr|-||Ꮓꮘꮟ ꭺꮺꮃꮕꭿ|Ꭲꭼᏹ ꭺꮺꮈꮕ|Ꭷꮑꮜꭲᏹ;Ꮻꭶꮕꮕꭿ ꭺꮺꮈ;Ꭴꮅꮝꭸꮣ;Ꭴᏺꭲ;Ꭴᏺ
        km|-||បានដាក់ផ្កាយ|សេចក្ដី​ព្រាង|ប្រអប់ទទួល;អ៊ីមែល​​បាន​ផ្ញើ;សំខាន់;​សារ​ឥត​បានការ;ធុងសំរាម
        zh-Hant|?|未讀取|已加星號|草稿|重要事項=重要郵件;收件箱=收件匣;寄件備份;垃圾郵件;垃圾桶
        zh-CN|?|未读|已加星标|草稿|重要提示=重要;收件箱;已发邮件;垃圾邮件;已删除邮件
        ja|?|未読|スター付き|下書き|重要;受信トレイ;送信済みメール;迷惑メール;ゴミ箱
        ko|+|읽지 않음|별표표시;별표편지함|임시보관함|중요=중요편지함;받은편지함;보낸편지함;스팸함;휴지통;보관메일함;마지막으로 연 시간;개인정보 카테고리|* 카테고리
        """;

    /// <summary>Gmail's own names in one language.</summary>
    internal sealed class Language
    {
        internal string Code { get; }
        /// <summary>Exports have no name that is not here.</summary>
        internal bool Complete { get; }
        internal string? Unread { get; }
        internal HashSet<string> Starred { get; } = new(StringComparer.Ordinal);
        internal HashSet<string> Drafts { get; } = new(StringComparer.Ordinal);
        /// <summary>The names for one thing.</summary>
        internal List<HashSet<string>> Same { get; } = [];
        private readonly HashSet<string> _all = new(StringComparer.Ordinal);
        private readonly string _category = "";

        internal Language(string row)
        {
            string[] parts = row.Split('|');
            Code = parts[0];
            Complete = parts[1] == "+";
            if (parts[2].Length > 0) Add([Unread = Key(parts[2])]);
            Starred.UnionWith(Add(parts[3].Split(';')));
            Drafts.UnionWith(Add(parts[4].Split(';')));
            foreach (string names in parts[5].Split(';')) Add(names.Split('='));
            if (parts.Length > 6) _category = parts[6].Replace('\u00A0', ' ').Normalize();
        }

        // The words of the search are written small, and those of an export begin with a capital.
        private HashSet<string> Add(string[] names)
        {
            var same = names.Select(Key).Where(n => n.Length > 0).SelectMany(n => new[] { n, char.ToUpperInvariant(n[0]) + n[1..] }).ToHashSet(StringComparer.Ordinal);
            Same.Add(same);
            _all.UnionWith(same);
            return same;
        }

        internal bool Has(string key) => _all.Contains(key);
        internal bool IsUnread(string key) => Unread is not null && Same[0].Contains(key);

        /// <summary>Can be a name of Gmail that we do not know. Users can have such labels too.</summary>
        internal bool MayHave(string key) =>
            key.StartsWith("IMAP_", StringComparison.Ordinal) || (!Complete && !key.Contains('/')) || IsCategory(key);

        internal bool IsCategory(string key) => _category.Length > 0 &&
            (_category[0] == '*' ? key.EndsWith(_category[1..], StringComparison.OrdinalIgnoreCase) : key.StartsWith(_category, StringComparison.OrdinalIgnoreCase));

        internal IEnumerable<string> All => _all;
    }

    internal static readonly IReadOnlyList<Language> Languages = Table.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(r => new Language(r.TrimEnd('\r'))).ToList();

    // A spelling with other capitals still looks like a name of Gmail.
    private static readonly HashSet<string> AllNames = Languages.SelectMany(l => l.All).ToHashSet(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> AllStarred = Languages.SelectMany(l => l.Starred).ToHashSet(StringComparer.Ordinal);
    private static readonly HashSet<string> AllDrafts = Languages.SelectMany(l => l.Drafts).ToHashSet(StringComparer.Ordinal);

    /// <summary>The language of a file and whether its name for unread is certain. Null when the language is not known.</summary>
    /// <param name="Labels">Every label that was seen. What it proves does not hold for a mail with another one.</param>
    /// <param name="Doubtful">Names of which the file has two for the same.</param>
    internal sealed record Found(Language? Language, bool Certain, HashSet<string> Labels, HashSet<string> Doubtful)
    {
        internal static Found Nothing(HashSet<string> labels) => new(null, false, labels, []);
    }

    // The sources write apostrophes, accents and the space before a colon in French in different ways. Capitals count: Gmail
    // writes a name in one way, so "archived" is a label of the user.
    private static string Key(string name) => name.Trim().Normalize().Replace('\u00A0', ' ').Replace('\u2019', '\'');

    internal static List<string> Split(string value) => Split(value, null);

    /// <summary>The labels of one field. A label with a comma stands in quotes. Quotes within a label are part of it.</summary>
    /// <param name="quoted">Gets the labels that stand in quotes.</param>
    private static List<string> Split(string value, HashSet<string>? quoted)
    {
        var labels = new List<string>();
        var known = new HashSet<string>(StringComparer.Ordinal);
        value = value.Replace("\r", "").Replace("\n", "");
        for (int at = 0; at <= value.Length;)
        {
            while (at < value.Length && char.IsWhiteSpace(value[at])) at++;
            string? label = at < value.Length && value[at] == '"' ? Quoted(value, ref at) : null;
            if (label is not null) quoted?.Add(label.Trim());
            else
            {
                int end = value.IndexOf(',', at);
                if (end < 0) end = value.Length;
                label = value[at..end];
                at = end;
            }
            at++;
            label = label.Trim();
            if (label.Length > 0 && known.Add(label)) labels.Add(label);
        }
        return labels;
    }

    // Null when the quotes do not stand around the whole label.
    private static string? Quoted(string value, ref int at)
    {
        var label = new StringBuilder();
        for (int i = at + 1; i < value.Length; i++)
        {
            if (value[i] != '"') label.Append(value[i]);
            else if (i + 1 < value.Length && value[i + 1] == '"') label.Append(value[i++]);
            else
            {
                do i++; while (i < value.Length && char.IsWhiteSpace(value[i]));
                if (i < value.Length && value[i] != ',') return null;
                at = i;
                return label.ToString();
            }
        }
        return null;
    }

    /// <summary>Two different names of one language make it known, unless the labels fit another as well or better.</summary>
    internal static Found LanguageOf(IEnumerable<string> labels)
    {
        var keys = labels.Select(Key).ToHashSet(StringComparer.Ordinal);
        Found nothing = Found.Nothing(keys);
        var fits = Languages.Select(l => (Language: l, Names: keys.Where(l.Has).ToHashSet(StringComparer.Ordinal))).Where(f => f.Names.Count > 1).ToList();
        if (fits.Count == 0) return nothing;
        int most = fits.Max(f => f.Names.Count);
        var best = fits.Where(f => f.Names.Count == most).ToList();
        // One name of another language can be a label of the user. Two are no accident.
        if (fits.Any(f => f.Names.Count(n => !best[0].Names.Contains(n)) > 1)) return nothing;
        // Languages that share names must agree on what the labels mean.
        Language first = best[0].Language;
        if (best.Any(f => f.Language.Unread != first.Unread || !f.Names.SetEquals(best[0].Names) ||
            f.Names.Any(n => f.Language.Starred.Contains(n) != first.Starred.Contains(n) || f.Language.Drafts.Contains(n) != first.Drafts.Contains(n))))
            return nothing;
        // A language that shares its names with the best one, but has its own word for unread in the file, can be the real one.
        if (fits.Any(f => f.Names.Any(n => f.Language.IsUnread(n) && !first.IsUnread(n)))) return nothing;
        var doubtful = first.Same.Select(s => s.Where(keys.Contains).ToList()).Where(s => s.Count > 1).SelectMany(s => s).ToHashSet(StringComparer.Ordinal);
        // The word for unread must be in the file, or no label may be left that could be another word for it.
        // A known star or draft does not depend on knowing the word for unread.
        return new(first, first.Unread is not null && !doubtful.Any(first.IsUnread) && (keys.Any(first.IsUnread) || keys.All(first.Has)), keys, doubtful);
    }

    internal static GmailState Parse(string value, Found? file = null)
    {
        var quoted = new HashSet<string>(StringComparer.Ordinal);
        List<string> labels = Split(value, quoted);
        Found found = file ?? LanguageOf(labels);
        // Quotes that a label does not need can be part of its name. With a comma, they can also belong to two labels.
        bool Unsure(string label) => quoted.Contains(label) && (label.Contains(',') ? label.Split(',').Any(p => AllNames.Contains(Key(p.Replace("\"", "")))) : !label.Contains('"'));
        if (found.Language is not { } language)
            return new(null, false, false, labels, false)
            {
                StarLost = labels.Any(l => AllStarred.Contains(Key(l))),
                DraftLost = labels.Any(l => AllDrafts.Contains(Key(l))),
                Unverified = labels.Any(l => Unsure(l) || AllNames.Contains(Key(l)) || Languages.Any(x => x.IsCategory(Key(l)))),
            };
        bool Any(HashSet<string> names) => labels.Any(l => names.Contains(Key(l)) && !found.Doubtful.Contains(Key(l)));
        bool Lost(HashSet<string> names) => labels.Any(l => names.Contains(Key(l)) && found.Doubtful.Contains(Key(l)));
        var own = labels.Where(l => !language.Has(Key(l)) || found.Doubtful.Contains(Key(l))).ToList();
        bool certain = found.Certain && labels.All(l => found.Labels.Contains(Key(l))) && !own.Any(l => l.Contains(',') && Unsure(l));
        return new(certain ? labels.Any(l => language.IsUnread(Key(l))) : null, Any(language.Starred), Any(language.Drafts), own, certain)
        {
            StarLost = Lost(language.Starred),
            DraftLost = Lost(language.Drafts),
            Unverified = own.Any(l => Unsure(l) || found.Doubtful.Contains(Key(l)) || language.MayHave(Key(l))),
        };
    }

    private const int Overlap = 64 * 1024;

    /// <summary>The same where every mail is a file of its own.</summary>
    internal static Found LanguageOf(IEnumerable<MaildirStore.MailFile> files)
    {
        var labels = new HashSet<string>(StringComparer.Ordinal);
        foreach (MaildirStore.MailFile file in files)
            try
            {
                using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                foreach (Header header in HeaderList.Load(stream).Where(h => h.Field.Equals("X-Gmail-Labels", StringComparison.OrdinalIgnoreCase))) labels.UnionWith(Split(header.Value));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { }     // reported when its mail is read
        return LanguageOf(labels);
    }

    /// <summary>Reads the label fields of all mails in an mbox file, and nothing else.</summary>
    internal static Found LanguageOf(Stream mbox, int bufferSize = 1 << 20)
    {
        var labels = new HashSet<string>(StringComparer.Ordinal);
        bool crOnly = MboxShape.Read(mbox, search: false).CrOnly;
        mbox.Position = 0;
        byte[] buffer = new byte[bufferSize + 2 * Overlap];
        // Every part begins before the first field it looks at and ends after the last one, so that all are whole.
        for (int kept = 0, from = 0; ;)
        {
            int length = kept + mbox.ReadAtLeast(buffer.AsSpan(kept), buffer.Length - kept, throwOnEndOfStream: false);
            if (crOnly) buffer.AsSpan(kept, length - kept).Replace((byte)'\r', (byte)'\n');
            bool last = length < buffer.Length;
            int to = last ? length : length - Overlap;
            while (NextField(buffer.AsSpan(from, length - from)) is >= 0 and var found && from + found < to)
            {
                int start = from + found + 1, end = EndOfField(buffer.AsSpan(0, length), start);
                if (InHeader(buffer.AsSpan(Math.Max(0, start - Overlap), Math.Min(start, Overlap))) && Header.TryParse(buffer, start, end - start, out Header? header))
                    labels.UnionWith(Split(header.Value));
                from = start;
            }
            if (last) return LanguageOf(labels);
            Buffer.BlockCopy(buffer, to - Overlap, buffer, 0, kept = 2 * Overlap);
            from = Overlap;
        }
    }

    private static int NextField(ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<byte> field = "\nX-Gmail-Labels"u8;
        for (int at = 0; ; at++)
        {
            int next = data[at..].IndexOf((byte)'\n');
            if (next < 0 || data.Length - (at += next) <= field.Length) return -1;
            // Space before the colon is an old way to write a field.
            if (data[at + 1] is (byte)'X' or (byte)'x' && Ascii.EqualsIgnoreCase(data.Slice(at, field.Length), field) &&
                data[(at + field.Length)..].TrimStart(" \t"u8) is [(byte)':', ..]) return at;
        }
    }

    private static int EndOfField(ReadOnlySpan<byte> data, int start)
    {
        for (int at = start; ;)
        {
            int line = data[at..].IndexOf((byte)'\n');
            if (line < 0) return data.Length;
            at += line + 1;
            if (at == data.Length || data[at] is not ((byte)' ' or (byte)'\t')) return at;
        }
    }

    // A field in the text of a mail, or in a mail that is attached to it, does not count.
    private static bool InHeader(ReadOnlySpan<byte> before)
    {
        int lf = before.LastIndexOf("\n\n"u8), crlf = before.LastIndexOf("\n\r\n"u8);
        ReadOnlySpan<byte> block = before[Math.Max(lf < 0 ? 0 : lf + 2, crlf < 0 ? 0 : crlf + 3)..];
        if (block.StartsWith("\uFEFF"u8)) block = block[3..];
        return block.StartsWith("From "u8) || block.IndexOf("\nFrom "u8) >= 0;
    }
}
