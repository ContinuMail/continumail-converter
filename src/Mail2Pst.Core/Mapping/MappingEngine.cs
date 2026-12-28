// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mail2Pst.Core.Config;
using Mail2Pst.Core.Contacts;
using Mail2Pst.Core;

namespace Mail2Pst.Core.Mapping;

public static class MappingEngine
{
    /// <summary>
    /// Folder name used for sources in a "flatten" group that don't have a
    /// per-source <see cref="SourceConfig.TargetFolder"/> override.
    /// </summary>
    public const string DefaultFlattenFolderName = "Imported Mail";

    /// <summary>The folder name of a mail file. Thunderbird files have no extension, so a dot can be part of the name.</summary>
    internal static string MailFolderName(string path)
    {
        string name = Path.GetFileName(path);
        return Path.GetExtension(name).ToLowerInvariant() is ".mbox" or ".mbx" or ".mbs" ? name[..^Path.GetExtension(name).Length] : name;
    }

    public static List<PstOutputPlan> BuildPlan(ConversionConfig config)
    {
        var plans = new List<PstOutputPlan>();

        foreach (OutputGroupConfig output in config.Outputs)
        {
            var plan = new PstOutputPlan
            {
                Name = output.Name,
                MaxSizeBytes = checked(output.MaxSizeMB * 1024L * 1024L),
                IncludeEmptyFolders = output.IncludeEmptyFolders,
            };

            var usedMailKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (SourceConfig source in output.Sources ?? new List<SourceConfig>())
            {
                if (source.Type.Equals(Parsing.FolderWithoutMail.Search, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                IReadOnlyList<string> targetPath;
                bool mirrorDerived = false;
                if (source.TargetFolderPath is not null)
                    // An explicit path (even if empty/invalid) is treated as explicit — never
                    // silently falls back to a mode default. Invalid explicit targets are rejected
                    // up front by ConfigValidator in the real pipeline, and by GetOrCreateFolder's
                    // guard at write time; we do NOT mask them here by reverting to mode behaviour.
                    targetPath = source.TargetFolderPath.ToArray();        // copy: immutable snapshot
                else if (source.TargetFolder is not null)
                    // Same rule for the flat shorthand: an explicit (even empty) TargetFolder stays
                    // explicit. Using `is not null` (not IsNullOrEmpty) so an invalid "" is not
                    // silently converted into a mirror/flatten default.
                    targetPath = new[] { source.TargetFolder };
                else if (output.FolderMapping == FolderMappingMode.Mirror)
                {
                    // Mirror: one folder per source file. Sanitize the name (may be reserved,
                    // padded, or empty for "/x/.mbox") so it can't fail ConfigValidator / CreateChildFolder,
                    // and warn whenever sanitizing changed it — a silent rename must never happen.
                    string rawStem = MailFolderName(source.Path);
                    string sanitizedStem = FolderNameValidator.Sanitize(rawStem, "Folder");
                    if (!string.Equals(sanitizedStem, rawStem, StringComparison.Ordinal))
                        plan.PlanningWarnings.Warn("mirror-folder-renamed",
                            $"Source '{source.Path}' has an invalid mirror folder name '{rawStem}' — using '{sanitizedStem}'.");
                    targetPath = new[] { sanitizedStem };
                    mirrorDerived = true;
                }
                else
                    targetPath = new[] { DefaultFlattenFolderName };        // flatten — intentional merge

                // Mirror-derived paths can silently collide (Project.mbox and Project.mbx both -> "Project",
                // or two sources sanitizing to the same fallback). Keep the first, suffix later ones
                // " (2)", " (3)", … (first free), and record a planning warning. Explicit/flatten targets
                // are left as-is — their merges are intentional.
                if (mirrorDerived && usedMailKeys.Contains(FolderPathKey.Join(targetPath)))
                {
                    string baseLeaf = targetPath[^1];
                    int n = 2;
                    string leaf;
                    do { leaf = $"{baseLeaf} ({n})"; n++; }
                    while (usedMailKeys.Contains(FolderPathKey.Join(new[] { leaf })));
                    plan.PlanningWarnings.Warn("mirror-folder-collision",
                        $"Source '{source.Path}' maps to mail folder '{baseLeaf}', already used — using '{leaf}' instead.");
                    targetPath = new[] { leaf };
                }
                usedMailKeys.Add(FolderPathKey.Join(targetPath));

                plan.SourceMappings.Add(new SourceMapping { Source = source, TargetFolderPath = targetPath });
            }

            // Build contact mappings.
            foreach (ContactSourceConfig contact in output.Contacts ?? new List<ContactSourceConfig>())
            {
                IReadOnlyList<string> target = contact.TargetFolderPath
                    ?? new[] { "Contacts", Path.GetFileNameWithoutExtension(contact.Path) };
                plan.ContactMappings.Add(new ContactMapping
                {
                    Source = contact,
                    TargetFolderPath = target,
                    Format = contact.Format == "thunderbird-mab"
                        ? AddressBookFormat.ThunderbirdMab : AddressBookFormat.ThunderbirdSqlite,
                });
            }

            // Plan-stage item-type collision check: a contact folder path must not equal a mail folder path.
            var mailPathKeys = new HashSet<string>(
                plan.SourceMappings.Select(m => FolderPathKey.Join(m.TargetFolderPath)),
                StringComparer.OrdinalIgnoreCase);
            foreach (ContactMapping cm in plan.ContactMappings)
            {
                string key = FolderPathKey.Join(cm.TargetFolderPath);
                if (mailPathKeys.Contains(key))
                    throw new ConfigValidationException(
                        $"Contact folder '{key}' collides with a mail folder of a different item type in output '{output.Name}'.");
            }

            // Build task mappings.
            foreach (CalendarSourceConfig cal in output.Calendars ?? new List<CalendarSourceConfig>())
            {
                if (!cal.IncludeTasks)
                    continue;
                IReadOnlyList<string> target = cal.TaskFolderPath
                    ?? new[] { "Tasks", cal.CalId };
                plan.TaskMappings.Add(new TaskMapping
                {
                    Source = cal,
                    TargetFolderPath = target,
                });
            }

            // Build appointment mappings.
            foreach (CalendarSourceConfig cal in output.Calendars ?? new List<CalendarSourceConfig>())
            {
                if (!cal.IncludeAppointments)
                    continue;
                IReadOnlyList<string> target = cal.AppointmentFolderPath
                    ?? new[] { "Calendars", cal.CalId };
                plan.AppointmentMappings.Add(new AppointmentMapping
                {
                    Source = cal,
                    TargetFolderPath = target,
                });
            }

            // Plan-stage item-type collision check: task and appointment folder paths must not
            // equal a mail, contact, task, or appointment folder path of a different item type.
            // Build one unified key set covering mail + contacts, then check tasks and appointments
            // against each other and against that set.
            var mailAndContactKeys = new HashSet<string>(
                plan.SourceMappings.Select(m => FolderPathKey.Join(m.TargetFolderPath))
                    .Concat(plan.ContactMappings.Select(m => FolderPathKey.Join(m.TargetFolderPath))),
                StringComparer.OrdinalIgnoreCase);

            var taskKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (TaskMapping tm in plan.TaskMappings)
            {
                string key = FolderPathKey.Join(tm.TargetFolderPath);
                if (mailAndContactKeys.Contains(key))
                    throw new ConfigValidationException(
                        $"Task folder '{key}' collides with a mail or contact folder of a different item type in output '{output.Name}'.");
                taskKeys.Add(key);
            }

            foreach (AppointmentMapping am in plan.AppointmentMappings)
            {
                string key = FolderPathKey.Join(am.TargetFolderPath);
                if (mailAndContactKeys.Contains(key) || taskKeys.Contains(key))
                    throw new ConfigValidationException(
                        $"Appointment folder '{key}' collides with a mail, contact, or task folder of a different item type in output '{output.Name}'.");
            }

            plans.Add(plan);
        }

        SavedSearches.SavedSearchWriter.Prepare(config, plans);
        plans.ForEach(p => p.ToDoBar = config.IncludeToDoBar);
        Writing.OutgoingViews.Prepare(config, plans);
        // Thunderbird puts -1 behind the name of a server for its second account, which is also the name of a first part.
        foreach (PstOutputPlan plan in plans)
            for (string next = "part"; plans.Any(p => p != plan && (Writing.PstPartManager.IsPartOf(p.Name, plan.Name, plan.PartMark)
                || (p.Name + p.PartMark).Equals(plan.Name + plan.PartMark, StringComparison.OrdinalIgnoreCase))); next = "-") plan.PartMark += next;
        return plans;
    }
}
