using System.Text;
using DiskAtlas.Core.Volume;

namespace DiskAtlas.Core;

public static partial class IndexStore
{
    private const int JournalMagic = 0x314a4144;
    private const int MaxBatchBytes = 32 << 20;

    // The USN cursor and the changes it covers form one transaction. A torn tail
    // leaves the previous cursor intact, so Windows can supply the missing records.
    internal static bool CommitChanges(IndexEngine engine, VolumeIndex volume,
        List<UsnRecord> records, long next, string? snapshot)
    {
        lock (SaveGate)
        {
            if (!ReferenceEquals(engine.GetVolume(volume.Letter),volume)) return false;
            long previous=volume.NextUsn;
            engine.ApplyUsnBatch(volume.Letter,records);
            volume.NextUsn=next;
            volume.LastSyncUtc=DateTime.UtcNow;
            if (snapshot == null) return true;
            if (next<=previous || records.Count>500_000 || !File.Exists(snapshot)) return false;
            try
            {
                using var bytes=new MemoryStream();
                using var writer=new BinaryWriter(bytes,Encoding.UTF8,true);
                writer.Write(JournalMagic);
                writer.Write(volume.Letter);
                writer.Write(volume.Serial);
                writer.Write(volume.JournalId);
                writer.Write(volume.LastFullBuildUtc.Ticks);
                writer.Write(previous);
                writer.Write(next);
                writer.Write(volume.LastSyncUtc.Ticks);
                writer.Write(records.Count);
                foreach(var r in records)
                {
                    writer.Write(r.Frn);
                    writer.Write(r.ParentFrn);
                    writer.Write(r.Usn);
                    writer.Write(r.Timestamp);
                    writer.Write(r.Reason);
                    writer.Write(r.Attributes);
                    writer.Write(r.Name);
                    writer.Write(r.RecordLength);
                    if (bytes.Length>MaxBatchBytes) return false;
                }
                writer.Flush();
                var body=bytes.GetBuffer().AsSpan(0,(int)bytes.Length);
                string journalPath = snapshot + ".delta";
                var journal = new FileInfo(journalPath);
                long written = body.Length + 8L;
                if ((journal.Exists ? journal.Length : 0) + written > MaxBatchBytes) return false;
                DiskAtlas.Infra.IndexDiskSpace.Require(journalPath, written);
                using var file=new FileStream(journalPath,FileMode.Append,FileAccess.Write,FileShare.Read);
                using var output=new BinaryWriter(file,Encoding.UTF8,true);
                output.Write(body.Length);
                output.Write(body);
                output.Write(~UpdateCrc(uint.MaxValue,body));
                output.Flush();
                file.Flush(true);
                return file.Length < MaxBatchBytes;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    private static bool ReplayChanges(IndexEngine index,string path) =>
        FilenameIndexMaintenance.ReplayChanges(index, path, ReplayChangesCore);

    private static bool ReplayChangesCore(IndexEngine index,string path)
    {
        if (!File.Exists(path+".delta")) return true;
        try
        {
            using var file=new FileStream(path+".delta",FileMode.Open,FileAccess.Read,FileShare.ReadWrite);
            using var input=new BinaryReader(file);
            while(file.Position<file.Length)
            {
                int size=input.ReadInt32();
                if (size<=0 || size>MaxBatchBytes || size>file.Length-file.Position-4) return false;
                byte[] bytes=input.ReadBytes(size);
                if (bytes.Length!=size || ~UpdateCrc(uint.MaxValue,bytes)!=input.ReadUInt32()) return false;
                using var batch=new BinaryReader(new MemoryStream(bytes,false));
                if (batch.ReadInt32()!=JournalMagic) return false;
                var volume=index.GetVolume(batch.ReadChar());
                if(volume==null || batch.ReadUInt32()!=volume.Serial || batch.ReadInt64()!=volume.JournalId ||
                    batch.ReadInt64()!=volume.LastFullBuildUtc.Ticks) return false;
                long before=batch.ReadInt64(),next=batch.ReadInt64();
                if (next<=volume.NextUsn) continue;
                if (volume.NextUsn!=before) return false;
                var time = new DateTime(batch.ReadInt64(), DateTimeKind.Utc);
                int count=batch.ReadInt32();
                if (count<=0 || count>500_000 || count>size/45) return false;
                var changes=new List<UsnRecord>(count);
                for (int n=0;n<count;n++)
                    changes.Add(new UsnRecord(batch.ReadInt64(),batch.ReadInt64(),batch.ReadInt64(),
                        batch.ReadInt64(),batch.ReadUInt32(),batch.ReadUInt32(),batch.ReadString(),batch.ReadInt32()));
                if(batch.BaseStream.Position!=size) return false;
                index.ApplyUsnBatch(volume.Letter,changes);
                volume.NextUsn=next;
                volume.LastSyncUtc=time;
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or FormatException)
        {
            return false;
        }
    }
}
