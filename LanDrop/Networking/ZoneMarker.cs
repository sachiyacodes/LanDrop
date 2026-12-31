// Networking/ZoneMarker.cs
// Marks received files as coming from another computer (Windows "Mark of the Web")

using System;
using System.IO;

namespace LanDrop.Networking
{
    internal static class ZoneMarker
    {
        // Zone 3 is "Internet": Windows then warns before running a received program.
        internal const string Content = "[ZoneTransfer]\r\nZoneId=3\r\n";

        internal static string StreamPath(string filePath) => filePath + ":Zone.Identifier";

        /// <summary>
        /// Add the mark. Returns false when it cannot be stored, for example on FAT32 or exFAT
        /// drives, which have no alternate data streams. A missing mark must not fail the transfer.
        /// </summary>
        public static bool TryMark(string filePath)
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                File.WriteAllText(StreamPath(filePath), Content);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                          or NotSupportedException or ArgumentException)
            {
                return false;
            }
        }
    }
}
