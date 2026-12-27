// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Text;
using PSTFileFormat;
using Xunit;

namespace Mail2Pst.Core.Tests.Vendor;

public class LongTextTests
{
    [Fact]
    public void A_long_text_that_was_read_is_never_older_than_the_mail()
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pst");
        try
        {
            PSTFile.CreateEmptyStore(path);
            var file = new PSTFile(path, FileAccess.ReadWrite, WriterCompatibilityMode.Outlook2007RTM);
            try
            {
                file.BeginSavingChanges();
                PropertyContext pc = PropertyContext.CreateNewPropertyContext(file);
                PropertyID headers = (PropertyID)0x007D, body = (PropertyID)0x1000;
                string one = new('a', 5000), two = new('b', 5000), other = new('c', 9000);
                pc.SetStringProperty(headers, one);
                Assert.Equal(one, pc.GetStringProperty(headers));
                Assert.Same(pc.GetStringProperty(headers), pc.GetStringProperty(headers));     // read once
                pc.SetStringProperty(body, other);
                Assert.Equal(one, pc.GetStringProperty(headers));
                Assert.Equal(other, pc.GetStringProperty(body));
                pc.SetStringProperty(headers, two);
                Assert.Equal(two, pc.GetStringProperty(headers));
                pc.SetExternalProperty(headers, PropertyTypeName.PtypString, Encoding.Unicode.GetBytes(one));
                Assert.Equal(one, pc.GetStringProperty(headers));
                pc.Restore = (_, text) => text + "!";
                Assert.Equal(one + "!", pc.GetStringProperty(headers));
                pc.RemoveProperty(headers);
                Assert.Null(pc.GetStringProperty(headers));
                pc.SetExternalProperty(headers, PropertyTypeName.PtypString, new MemoryStream(Encoding.Unicode.GetBytes(two)), two.Length * 2, default);
                Assert.Equal(two + "!", pc.GetStringProperty(headers));
            }
            finally { file.CloseFile(); }
        }
        finally { File.Delete(path); }
    }
}
