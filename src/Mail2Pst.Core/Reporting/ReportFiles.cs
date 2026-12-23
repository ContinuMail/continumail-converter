// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System.IO;

namespace Mail2Pst.Core.Reporting;

internal static class ReportFiles
{
    /// <summary>Saves both reports under the first number free for both. Never replaces a file.</summary>
    internal static string Write(string basePath, string json, string text)
    {
        for (int number = 1; ; number++)
        {
            string path = number == 1 ? basePath : $"{basePath}-{number}";
            string jsonPath = path + ".json", textPath = path + ".txt";
            if (Path.Exists(jsonPath) || Path.Exists(textPath)) continue;
            bool jsonMade = false, textMade = false;
            try
            {
                using (var file = new StreamWriter(new FileStream(jsonPath, FileMode.CreateNew))) { jsonMade = true; file.Write(json); }
                using (var file = new StreamWriter(new FileStream(textPath, FileMode.CreateNew))) { textMade = true; file.Write(text); }
                return jsonPath;
            }
            catch (System.Exception ex) when (ex is IOException or System.UnauthorizedAccessException)
            {
                bool taken = !jsonMade && Path.Exists(jsonPath) || jsonMade && !textMade && Path.Exists(textPath);
                if (textMade) File.Delete(textPath);
                if (jsonMade) File.Delete(jsonPath);
                if (!taken) throw;   // otherwise another run took this number meanwhile
            }
        }
    }
}
