using Xunit;

namespace MyHub.VideoHosting.Tests
{
    /// <summary>
    /// Colon-separated video lengths and the seconds they mean, shared by the tests of
    /// DeoVRService.ParseVideoLengthSeconds and VideoProcessingJob.ParseLengthToSeconds so the two parsers are held
    /// to the same reading: two parts are minutes and seconds, three parts are hours, minutes and seconds.
    /// </summary>
    public static class VideoLengthRows
    {
        public static TheoryData<string, int> ColonLengths => new()
        {
            { "2:05", 125 },       // two parts: minutes and seconds
            { "05:30", 330 },      // two parts with leading zeros
            { "0:59", 59 },        // two parts, under a minute
            { "90:00", 5400 },     // two parts, an hour and a half written as minutes
            { "1:02:03", 3723 },   // three parts: hours, minutes and seconds
            { "00:00:01", 1 },     // three parts, one second
            { "x:05", 0 },         // two parts, not a number
        };
    }
}
