// SPDX-FileCopyrightText: 2026 Aksel Visby (ContinuMail)
// SPDX-License-Identifier: GPL-3.0-or-later
#nullable enable
using System;
using System.Globalization;
using Mail2Pst.Core.Reverse;
using PSTFileFormat;

namespace Mail2Pst.Core.Writing;

/// <summary>A follow-up flag with the properties that Outlook 16 writes for it.</summary>
internal static class FollowUpWriter
{
    internal static void Write(PSTFile file, PropertyContext pc, FollowUpFlag flag, string subject)
    {
        PropertyID Common(int id) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Common));
        PropertyID Task(int id) => file.NameToIDMap.ObtainIDFromName(new PropertyName((PropertyLongID)id, PropertySetGuid.PSETID_Task));

        if (flag.Status != 0)
        {
            bool done = flag.Status == FollowUpFlag.Finished;
            pc.SetInt32Property(PropertyID.PidTagFlagStatus, flag.Status);
            if (flag.Colour != 0) pc.SetInt32Property(PropertyID.PidTagFollowupIcon, flag.Colour);
            if (flag.Text is { } text) pc.SetStringProperty(Common(0x8530), text);
            pc.SetInt32Property(Task(0x8101), done ? 2 : 0);
            pc.SetExternalProperty(Task(0x8102), PropertyTypeName.PtypFloating64, BitConverter.GetBytes(done ? 1.0 : 0.0));
            pc.SetBooleanProperty(Task(0x811C), done);
            if (flag.Completed is { } day) pc.SetDateTimeProperty(Task(0x810F), day);
            if (flag.CompletedAt is { } at) pc.SetDateTimeProperty((PropertyID)0x1091, at);
        }
        if (flag.ToDo) pc.SetInt32Property((PropertyID)0x0E2B, 1);
        if (flag.ToDo || flag.Title is not null) pc.SetStringProperty(Common(0x85A4), flag.Title ?? subject);
        if (flag.Order?.Split('/') is [var ticks, var within])
        {
            pc.SetDateTimeProperty(Common(0x85A0), new DateTime(long.Parse(ticks, CultureInfo.InvariantCulture), DateTimeKind.Utc));
            if (within.Length > 0) pc.SetStringProperty(Common(0x85A1), within);
        }
        if (FollowUpTime.Text(flag) is { } times) pc.SetStringProperty((PropertyID)PropertyNameToIDMap.GetOrCreateStringNamedProperty(file, 2, FollowUpTime.PropertyName), times);
        Date(flag.Start, 0x8104, 0x8516);
        Date(flag.Due, 0x8105, 0x8517);
        if (flag.Reminder is { } ring)
        {
            pc.SetDateTimeProperty(Common(0x8502), ring);
            pc.SetDateTimeProperty(Common(0x8560), flag.Snoozed ?? ring);
        }
        if (flag.Reminder is not null || flag.Status == FollowUpFlag.Finished) pc.SetBooleanProperty(Common(0x8503), flag.Reminder is not null);

        void Date(DateTime? value, int day, int common)
        {
            if (value is not { } date) return;
            pc.SetDateTimeProperty(Task(day), date);
            pc.SetDateTimeProperty(Common(common), date.TimeOfDay == TimeSpan.Zero ? FollowUpReturn.MidnightOf(date) : date);
        }
    }
}
