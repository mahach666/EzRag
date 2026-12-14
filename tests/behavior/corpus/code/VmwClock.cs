using System;

namespace Vmw.Core
{
    /// <summary>
    /// The only clock that VMW services may use. Logs, journals and reports are written in station time
    /// (UTC+4). Never call DateTime.Now or DateTime.UtcNow in service code: use VmwClock.StationNow().
    /// </summary>
    public static class VmwClock
    {
        private static readonly TimeSpan StationOffset = TimeSpan.FromHours(4);

        public static DateTime StationNow() => DateTime.UtcNow + StationOffset;

        public static string StationStamp() => StationNow().ToString("yyyy-MM-dd'T'HH:mm:ss");
    }
}
