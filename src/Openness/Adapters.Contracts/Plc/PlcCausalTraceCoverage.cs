using System.Collections.Generic;
using System.Linq;

namespace TiaMcp.Adapters.Contracts
{
    // Records which code blocks a causal trace could read and words its conclusion. Finding no write site is a result only
    // when every code block in the scope was read in full. The caller adds the warning of a block it had to skip.
    public sealed class PlcCausalTraceCoverage
    {
        private readonly string _blockScope;
        private readonly int _codeBlocks;
        private readonly List<object?> _warnings;
        private int _exportedOnly;
        private int _partlyRead;

        public PlcCausalTraceCoverage(string? blockScope, int codeBlocks, List<object?> warnings)
        {
            _blockScope = blockScope ?? "";
            _codeBlocks = codeBlocks;
            _warnings = warnings;
        }

        public int AnalyzedBlocks { get; private set; }

        // Every code block in the scanned scope was read. This does not prove that nothing else writes the tag.
        public bool Complete => _codeBlocks > 0 && NotFullyRead == 0;

        private int NotFullyRead => _codeBlocks - AnalyzedBlocks + _partlyRead;

        public void InterfaceOnly(string blockName, bool knowHowProtected) => NotAnalysed(blockName, knowHowProtected
            ? "the block is know-how protected and its export holds only the interface."
            : "V14 SP1 exports only the interface of an SCL block.");

        // unread names the language of each of these networks that the parser could not read.
        public void Analyzed(string blockName, int networks, IReadOnlyCollection<string> unread)
        {
            if (networks == 0)
            {
                NotAnalysed(blockName, "the export holds no network.");
                return;
            }
            AnalyzedBlocks++;
            if (unread.Count == 0) return;
            _partlyRead++;
            var reasons = unread.GroupBy(reason => reason).Select(group => group.Key + ": " + group.Count());
            _warnings.Add($"Partly analysed '{blockName}': {unread.Count} network(s) not read ({string.Join(", ", reasons)}). "
                + "The trace reads only SCL, LAD and FBD networks whose source is exported.");
        }

        public void NotAnalysed(string blockName, string reason)
        {
            _exportedOnly++;
            _warnings.Add($"Not analysed '{blockName}': {reason}");
        }

        public string Summary(string tag, int writeSites, int readSites, int conditions)
        {
            const string notScanned = "Blocks in software units and system blocks are not scanned.";
            const string scanned = " Scanned: the PLC's own program blocks, not blocks in software units or system blocks.";
            const string recognised = "the trace recognises only coils (=, S, R) and simple ':=' assignments";
            const string sources = "be set by HMI, an instruction's output, a write to the whole structure that contains the tag, "
                + "an access by absolute address, the instance data of a call, an indirect/optimized access this parser does not resolve, "
                + "or the name differs from the project symbol.";
            string matching = _blockScope.Length == 0 ? "" : $" matching blockScope '{_blockScope}'";
            string within = _blockScope.Length == 0 ? "" : $" within blockScope '{_blockScope}'";
            string notRead = $"{NotFullyRead} of {_codeBlocks} code block(s){matching} were not (fully) analysed";

            if (_codeBlocks == 0)
                return matching.Length == 0
                    ? "INCONCLUSIVE: no code block was found among the PLC's own program blocks; no trace was performed. " + notScanned
                    : $"INCONCLUSIVE: none of the PLC's own program blocks matches blockScope '{_blockScope}'; no trace was performed. "
                        + "Check blockScope, a regular expression for block names. " + notScanned;
            if (AnalyzedBlocks == 0)
                return $"INCONCLUSIVE: none of {_codeBlocks} code block(s){matching} could be "
                    + (_exportedOnly == 0 ? "exported/parsed" : "analysed") + " (see warnings); no trace was performed.";

            if (writeSites > 0)
            {
                var gaps = new List<string>();
                if (readSites > 0) gaps.Add($"{readSites} more network(s) use the tag (see readSites)");
                if (!Complete) gaps.Add(notRead + " (see warnings)");
                gaps.Add($"only the PLC's own program blocks{matching} were scanned, not blocks in software units or system blocks");
                return $"'{tag}' is written at {writeSites} site(s). {conditions} distinct gating condition operand(s) found. "
                    + "Live-read those with GetPlcLiveValuesS7 to see which is currently driving the value. "
                    + "There may be other write sites: " + string.Join("; ", gaps) + ".";
            }
            if (!Complete)
                return readSites > 0
                    ? $"INCONCLUSIVE: no write to '{tag}' was recognised, but {notRead} (see warnings). "
                        + $"{readSites} network(s) use the tag (see readSites) and may still write it: {recognised}." + scanned
                    : $"INCONCLUSIVE: no write to '{tag}' was found, but {notRead}, so a write there cannot be excluded (see warnings). "
                        + $"It may also {sources}" + scanned;
            return readSites > 0
                ? $"No write to '{tag}' was recognised{within}, but {readSites} network(s) use the tag (see readSites) and may still write it: "
                    + recognised + "." + scanned
                : $"No block writes '{tag}'{within}. It may {sources}" + scanned;
        }
    }
}
