// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

// Writes every calendar and task folder of a PST as an iCalendar file, for tools/fidelity/calendar_out.py.
//   calendar-export <file.pst> <new folder> [address of the user ...]
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Mail2Pst.Core.Reverse;
using Mail2Pst.Core.Reverse.Items;
using PSTFileFormat;

Console.OutputEncoding = new UTF8Encoding(false);
if (args.Length < 2) { Console.Error.WriteLine("calendar-export <file.pst> <new folder> [address of the user ...]"); return 1; }
if (Directory.Exists(args[1])) { Console.Error.WriteLine("The folder is already there."); return 1; }
Directory.CreateDirectory(args[1]);
HashSet<string> user = args.Skip(2).ToHashSet(StringComparer.OrdinalIgnoreCase);
var all = new List<object>();
var file = new PSTFile(args[0], FileAccess.Read);
try { Walk(file.TopOfPersonalFolders, []); }
finally { file.CloseFile(); }
Console.WriteLine(JsonSerializer.Serialize(all));
return 0;

void Walk(PSTFolder folder, string[] path)
{
    string kind = folder.PC.GetStringProperty(PropertyID.PidTagContainerClass) ?? "";
    if (kind.StartsWith("IPF.Appointment", StringComparison.OrdinalIgnoreCase) || kind.StartsWith("IPF.Task", StringComparison.OrdinalIgnoreCase))
    {
        string target = Path.Combine(args[1], $"{all.Count}.ics");
        var issues = new List<object>();
        CalendarExport count = CalendarItems.Export(file, folder, target, (text, code, origin, items) => issues.Add(new { code, text, origin = origin.ToString(), items }), new(() => DirectoryAddresses.Of(args[0], default)), user);
        // The rows that do not hold on their own say where to look.
        bool holds = CalendarReadback.Holds(file, folder, null, target, count.Said, default);
        var wrong = new List<int>();
        for (int i = 0, rows = holds ? 0 : folder.GetContentsTable()?.RowCount ?? 0; i < rows; i++)
        {
            string one = $"{target}.{i}"; var row = new HashSet<int> { i };
            CalendarExport own = CalendarItems.Export(file, folder, one, (_, _, _, _) => { }, new(() => DirectoryAddresses.Of(args[0], default)), user, rows: row);
            if (!CalendarReadback.Holds(file, folder, row, one, own.Said, default)) wrong.Add(i);     // its file stays
            else File.Delete(one);
        }
        all.Add(new { holds, wrong, path, file = File.Exists(target) ? target : null, count.Events, count.Tasks, count.Omitted, issues });
    }
    foreach (PSTFolder child in folder.GetChildFolders()) Walk(child, [.. path, child.DisplayName]);
}
