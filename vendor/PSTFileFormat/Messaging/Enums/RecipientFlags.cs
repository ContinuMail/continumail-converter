using System;

namespace PSTFileFormat
{
    [Flags]
    public enum RecipientFlags
    {
        SendableAttendee = 0x0001,
        MeetingOrganizer = 0x0002,
        ExceptionalResponse = 0x0010,   // the answer is one to this date of a series
        ExceptionalDeleted = 0x0020,    // somebody of the series who is not on this date
    }
}
