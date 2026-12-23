// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text.Json;

/// <summary>What a stored result belongs to: another build or deadline is another campaign.</summary>
record CampaignId(string Build, int First, DateTimeOffset Deadline);

/// <summary>Decides whether a campaign may start or resume, and whether it succeeded.</summary>
static class Campaign
{
    private const string FileName = "campaign.json";

    /// <summary>0 only when cases passed, none failed, and the run ended as planned or was stopped by the operator.</summary>
    public static int ExitCode(int passed, int failed, string reason) =>
        passed > 0 && failed == 0 && (reason is "deadline" or "case limit" or "operator") ? 0 : 1;

    /// <summary>The reason not to use this directory, or null.</summary>
    public static string? Refusal(string root, CampaignId id, DateTimeOffset now)
    {
        string file = Path.Combine(root, FileName);
        if (File.Exists(file))
            return File.ReadAllText(file) == JsonSerializer.Serialize(id) ? null
                : "The directory holds results of another build or deadline. Use a new directory.";
        if (File.Exists(Path.Combine(root, "finished.json")) || File.Exists(Path.Combine(root, "events.jsonl")))
            return "The directory holds results that do not say which build they belong to. Use a new directory.";
        return id.Deadline <= now ? "The deadline has passed." : null;
    }

    public static void Register(string root, CampaignId id) =>
        File.WriteAllText(Path.Combine(root, FileName), JsonSerializer.Serialize(id));
}
