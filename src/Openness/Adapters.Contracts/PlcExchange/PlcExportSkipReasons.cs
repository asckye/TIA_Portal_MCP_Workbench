namespace TiaMcp.Adapters.Contracts
{
    // Fixed Evidence["reason"] values of an analysis export that skips blocks. Never a native message.
    public static class PlcExportSkipReasons
    {
        public const string Inconsistent = "inconsistent";
        public const string KnowHowProtected = "know-how-protected";
        public const string ExportRefused = "export-refused";
        // The next four end the export; the blocks after them are not-attempted.
        public const string ConnectionOrProjectLost = "connection-or-project-lost";
        public const string Interrupted = "interrupted";
        public const string OfflineNotConfirmed = "offline-not-confirmed";
        public const string OutputNotWritable = "output-not-writable";
        public const string NotAttempted = "not-attempted";

        public static bool Continues(string reason) => reason is KnowHowProtected or ExportRefused;
        public static bool Stops(string reason) => reason is ConnectionOrProjectLost or Interrupted or OfflineNotConfirmed or OutputNotWritable;
    }
}
