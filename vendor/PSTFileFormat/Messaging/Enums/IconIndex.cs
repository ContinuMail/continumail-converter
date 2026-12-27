
namespace PSTFileFormat
{
    // http://msdn.microsoft.com/en-us/library/cc815472.aspx
    public enum IconIndex
    {
        NewMail = -1,
        SingleInstanceAppointment = 0x00000400,
        RecurringAppointment =  0x00000401,
        SingleInstanceMeeting = 0x00000402, // [ContinuMail 2026]
        RecurringMeeting = 0x00000403,      // [ContinuMail 2026]
    }
}
