using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using TiaMcp.Adapters.Contracts;

namespace TiaMcp.Adapters
{
    internal sealed class PlcBatchExportSource
    {
        internal string Path="";
        internal bool Consistent;
        internal bool KnowHowProtected;
        // True only while the export callback repeats the offline check.
        internal bool OfflineCheckRunning;
        internal PlcBlockXmlCapability Capability=new PlcBlockXmlCapability();
        internal Action<FileInfo> Export=null!;
    }
    internal sealed class PlcBlockInconsistentException : InvalidOperationException
    {
        internal PlcBlockInconsistentException() : base("Block is no longer consistent.") { }
    }
    internal static class PlcBatchExportPolicy
    {
        internal const int MaximumItems=256;
        internal static string Hash(string value)
        { using(var sha=SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-","").ToLowerInvariant(); }
        internal static PlcBatchExportResult Run(string kind,string project,string software,string group,bool recursive,string directory,int maxItems,
                bool dryRun,string expectedInventoryHash,IEnumerable<PlcBatchExportSource> inventory,Action requireOffline,Func<FileInfo,Action<FileInfo>,string
                ?>? publish=null,string unitName="",bool stripVolatile=false,bool skipUnavailable=false,
                Func<string>? projectPath=null)
        {
            if(kind!="blocks" && kind!="types" && kind!="tagTables") throw new AdapterPreconditionException("Unknown batch kind.","kind");
            if(maxItems<1 || maxItems>MaximumItems)
                throw new AdapterPreconditionException("maxItems must be between 1 and 256; oversized inventories are refused, never truncated.","maxItems");
            if(!Path.IsPathRooted(directory)) throw new AdapterPreconditionException("An absolute existing export directory is required.","exportPath");
            var root=new DirectoryInfo(TiaMcp.Shared.NativeInputPolicy.FullPath(directory));
            if(!root.Exists) throw new AdapterPreconditionException("Export directory must already exist.","exportPath");
            for(var ancestor=root; ancestor!=null; ancestor=ancestor.Parent)
                if((ancestor.Attributes & FileAttributes.ReparsePoint)!=0)
                    throw new AdapterPreconditionException("Export directory ancestry cannot contain reparse points.","exportPath");
            var sources=inventory.Take(maxItems+1).OrderBy(x=>x.Path,StringComparer.Ordinal).ToArray();
            if(sources.Length>maxItems)
                throw new AdapterPreconditionException("Complete inventory exceeds maxItems; narrow the exact group scope.","groupPath");
            if(sources.Select(x=>x.Path).Distinct(StringComparer.Ordinal).Count()!=sources.Length)
                throw new AdapterPreconditionException("Ambiguous inventory paths.","groupPath");
            if(!skipUnavailable) TiaMcp.Shared.NativeExportPolicy.RequireConsistent(kind,sources.Where(x=>!x.Consistent).Select(x=>x.Path),"groupPath");
            var result=new PlcScopedBatchExportResult {
                Executed=!dryRun,ProjectFile=project,SoftwarePath=software,UnitName=unitName,GroupPath=group,Recursive=recursive };
            result.Items=sources.Select(source=>new PlcBatchExportItem {
                ObjectPath=PlcExchangePolicy.ObjectPath(source.Path),
                // Hash the full canonical path; never place a PLC name in a filesystem path.
                // Prefix avoids reserved Windows devices; fixed ASCII avoids traversal/case collisions.
                OutputFile=PlcFoundationPolicy.XmlOutput(Path.Combine(root.FullName,kind+"-"+Hash(source.Path)+".xml"),
                    kind == "tagTables" ? "exportDirectory" : "exportPath").FullName,
                Status=source.Consistent ? "planned" : "inconsistent",XmlContent=source.Capability.Content,Warnings=source.Capability.Warnings
            }).ToArray();
            if(result.Items.Select(x=>x.OutputFile).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=sources.Length)
                throw new AdapterPreconditionException("Export destination collision.","exportPath");
            result.InventoryHash=
                Hash(kind+"\n"+project+"\n"+software+"\n"+group+"\n"+recursive+"\n"+string
                    .Join("\n",result.Items.Select(x=>x.ObjectPath+"\t"+x.Status+"\t"+x.XmlContent+"\t"+x.OutputFile))
                    +(unitName=="" ? "" : "\nunit:"+unitName)+"\nstripVolatile:"+stripVolatile
                    +(skipUnavailable ? "\nskipUnavailable" : ""));
            if(dryRun) return result;
            if(!string.Equals(expectedInventoryHash,result.InventoryHash,StringComparison.Ordinal))
                throw new AdapterPreconditionException("Execution requires the exact inventory hash from a fresh preview.","expectedInventoryHash");
            bool stopped=false,attempted=false;
            for(int i=0;i<sources.Length;i++)
            {
                var item=result.Items[i];
                if(item.Status=="inconsistent") { item.Evidence["reason"]=PlcExportSkipReasons.Inconsistent; continue; }
                if(stopped)
                {
                    item.Status="not-attempted";
                    if(skipUnavailable) item.Evidence["reason"]=PlcExportSkipReasons.NotAttempted;
                    continue;
                }
                bool first=!attempted,offline=false;
                attempted=true;
                try
                {
                    requireOffline();
                    offline=true;
                    var file=new FileInfo(TiaMcp.Shared.NativeInputPolicy.FullPath(item.OutputFile));
                    var recovery=publish!=null ? publish(file,sources[i].Export)
                        : PlcExportPublication.Publish(file,sources[i].Export,stripVolatile,value=>item.VolatileNormalized=value);
                    item.Status="exported";
                    if(recovery!=null) item.Evidence["recoveryDirectory"]=recovery;
                }
                catch(AdapterPreconditionException) when(first) { throw; }
                catch(Exception error)
                {
                    item.Status="failed"; stopped=true; result.OutcomeUnknown=false;
                    // Preserve only allowlisted publication evidence, never native messages/XML.
                    foreach(var name in new[]{"outputFile","stagedFile","recoveryDirectory","exportPhase","stagedSha256"})
                        if(error.Data[name] is string value) item.Evidence[name]=value;
                    if(!skipUnavailable) continue;
                    RemoveStaging(root,item.Evidence);
                    string reason=SkipReason(error,offline,sources[i],project,requireOffline,projectPath);
                    item.Evidence["reason"]=reason;
                    // It was consistent in the inventory only; nothing was exported.
                    if(reason==PlcExportSkipReasons.Inconsistent) { item.Status="inconsistent"; stopped=false; continue; }
                    item.Evidence["exceptionType"]=error.GetBaseException().GetType().Name;
                    stopped=!PlcExportSkipReasons.Continues(reason);
                }
            }
            return result;
        }
        // Only a refusal of this one block lets an analysis go on; a failure that concerns the session, the PLC or the output directory ends it.
        private static string SkipReason(Exception error,bool offline,PlcBatchExportSource source,string project,Action requireOffline,
                Func<string>? projectPath)
        {
            string refused=source.KnowHowProtected ? PlcExportSkipReasons.KnowHowProtected : PlcExportSkipReasons.ExportRefused;
            if(TiaMcp.Shared.ProcessLossPolicy.IsConfirmedLoss(TiaMcp.Shared.ProcessLossPolicy.Reason(error)))
                return PlcExportSkipReasons.ConnectionOrProjectLost;
            if(NativeRefusalProbe.Interrupted(error)) return PlcExportSkipReasons.Interrupted;
            // A check that failed again inside the export callback is no refusal of the block either.
            if(!offline || source.OfflineCheckRunning || error is AdapterPreconditionException { ParamName: "offline-state" }) return OfflineReason(error);
            for(Exception? cause=error; cause!=null; cause=cause.InnerException)
            {
                if(cause is PlcBlockInconsistentException) return PlcExportSkipReasons.Inconsistent;
                // TIA can raise both for one block only. They are uncertain to every classifier below, so one probe of the session decides here.
                if(cause is COMException || cause.GetType().Name=="EngineeringObjectDisposedException")
                    return ProbeSession(project,requireOffline,projectPath) ?? refused;
            }
            if(HmiReadPolicy.ConnectionUnavailable(error)) return PlcExportSkipReasons.ConnectionOrProjectLost;
            if(!NativeRefusalProbe.AllowsRefusalProof(error)) return PlcExportSkipReasons.Interrupted;
            if(error is AdapterPreconditionException || error.Data["exportPhase"] is "create-stage" or "publish")
                return PlcExportSkipReasons.OutputNotWritable;
            return refused;
        }
        private static string OfflineReason(Exception error) => HmiReadPolicy.ConnectionUnavailable(error)
            ? PlcExportSkipReasons.ConnectionOrProjectLost : PlcExportSkipReasons.OfflineNotConfirmed;
        // Null when the PLC is still offline and the same project is still open; otherwise the reason that ends the export.
        private static string? ProbeSession(string project,Action requireOffline,Func<string>? projectPath)
        {
            try { requireOffline(); }
            catch(Exception error) /* swallow(probe-optional): a failed probe ends the export and keeps the results so far */ { return OfflineReason(error); }
            try
            {
                return projectPath!=null && string.Equals(projectPath(),project,StringComparison.Ordinal)
                    ? null : PlcExportSkipReasons.ConnectionOrProjectLost;
            }
            catch(Exception) /* swallow(probe-optional): a failed probe ends the export and keeps the results so far */
            { return PlcExportSkipReasons.ConnectionOrProjectLost; }
        }
        // An analysis never exposes a staged file: a later analysis of the directory would index it as a block. Links are never followed.
        private static void RemoveStaging(DirectoryInfo root,Dictionary<string,string> evidence)
        {
            if(!evidence.TryGetValue("recoveryDirectory",out var path)) return;
            try
            {
                var stage=new DirectoryInfo(path);
                if(!stage.Name.StartsWith(".tia-export-",StringComparison.Ordinal)
                    || !string.Equals(stage.Parent?.FullName,root.FullName.TrimEnd(Path.DirectorySeparatorChar),StringComparison.OrdinalIgnoreCase)) return;
                if(stage.Exists)
                {
                    if((stage.Attributes & FileAttributes.ReparsePoint)!=0) return;
                    foreach(var file in stage.GetFiles()) file.Delete();
                    stage.Delete(false);
                }
                foreach(var name in new[]{"stagedFile","recoveryDirectory","stagedSha256"}) evidence.Remove(name);
            }
            catch(Exception error) when(error is IOException or UnauthorizedAccessException) /* swallow(cleanup): a staging folder that stays is still named in the evidence */ { }
        }
    }
}
