// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.Text;

namespace Mail2Pst.Core.Reverse;

/// <summary>
/// Makes the smallest index (.msf) from which Thunderbird takes the name of a folder. It holds no mail and says that it
/// is out of date. Thunderbird then reads the mail file and keeps the name, also after Repair Folder and Compact. An
/// index that seemed to be up to date would make the folder look empty.
/// </summary>
internal static class MsfIndexWriter
{
    // Thunderbird 162 opens no index in which the tables for the mail are missing.
    private const string Head = """
        // <!-- <mdb:mork:z v="1.4"/> -->
        < <(a=c)> // (f=iso-8859-1)
          (80=ns:msg:db:row:scope:msgs:all)(81=ns:msg:db:table:kind:msgs)
          (82=ns:msg:db:row:scope:threads:all)(83=ns:msg:db:table:kind:allthreads)
          (84=ns:msg:db:row:scope:dbfolderinfo:all)
          (85=ns:msg:db:table:kind:dbfolderinfo)(86=version)(87=forceReparse)
          (88=folderName)(89=folderSize)(8A=folderDate)(8B=numMsgs)
          (8C=numNewMsgs)>

        """;

    /// <summary>The index of a saved search. Thunderbird refuses it when a value stands in the row and not in the list.</summary>
    internal static byte[] Search(string name, string terms, string scope, bool online)
    {
        static string Cell(string value)
        {
            var text = new StringBuilder();
            foreach (byte b in Encoding.UTF8.GetBytes(value))
                if (b is < 0x20 or > 0x7E || (char)b is '\\' or ')' or '(' or '$') text.Append('$').Append(b.ToString("X2"));
                else text.Append((char)b);
            return text.ToString();
        }
        string index = $$"""
            // <!-- <mdb:mork:z v="1.4"/> -->
            < <(a=c)> // (f=iso-8859-1)
              (9F=ns:msg:db:row:scope:dbfolderinfo:all)(A0=ns:msg:db:table:kind:dbfolderinfo)
              (AB=version)(AC=forceReparse)(AD=fixedBadRefThreading)(88=flags)
              (B1=searchStr)(B2=searchFolderUri)(B3=searchOnline)(B4=folderName)>
            <(80=1)(81=0)(83=24)(84={{Cell(terms)}})(85={{Cell(scope)}})(86={{Cell(name)}})>
            {1:^9F {(k^A0:c)(s=9u)}
              [1(^AB^80)(^AC^81)(^AD^80)(^88^83)(^B1^84)(^B2^85)(^B3^{{(online ? 80 : 81)}})(^B4^86)]}
            """;
        return Encoding.ASCII.GetBytes(index.ReplaceLineEndings("\n") + "\n");
    }

    public static byte[] Build(string folderName)
    {
        var text = new StringBuilder(Head.ReplaceLineEndings("\n"));
        text.Append("<(90=0)(91=1)(92=");
        foreach (byte b in Encoding.UTF8.GetBytes(folderName))
            if (b is < 0x20 or > 0x7E) text.Append('$').Append(b.ToString("X2"));
            else if ((char)b is '\\' or ')' or '$') text.Append('\\').Append((char)b);
            else text.Append((char)b);
        text.Append(")>\n{1:^80 {(k^81:c)(s=9)} }\n{FFFFFFFD:^82 {(k^83:c)(s=9)} }\n")
            .Append("{1:^84 {(k^85:c)(s=9u)} [1(^86=1)(^87^91)(^88^92)(^89^90)(^8A^90)(^8B^90)(^8C^90)]}\n");
        return Encoding.ASCII.GetBytes(text.ToString());
    }
}
