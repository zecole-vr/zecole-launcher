using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Zecole.Launcher.Quest;

namespace Zecole.Launcher.Pc
{
    /// <summary>
    /// Iron Rebellion (Steam). 파일 전체를 바꾸는 항목과, 몇 GB짜리 그림 파일(.resS)의 일부 구간만 바꾸는 항목을 함께 처리.
    /// 결과는 사용자의 원본에 "복사 / 구간 차분" 명령을 적용해 만듦 (묶음에 원본 게임 파일이 들어 있지 않음).
    /// 원본 백업: 게임 데이터 폴더의 KoreanPatchBackup-(빌드). 원본 복구가 끝나면 지움.
    /// </summary>
    internal sealed class IronRebellionSteam : PcPatch
    {
        private sealed class Item
        {
            public string Name, Target, Original, Patched; public long Offset = -1, Size, PatchedSize; public HashSet<string> Known; public object[] Ops;
            public bool Region => Offset >= 0;
        }
        private sealed class Plan { public Item I; public string Cur, Ready, Old; public byte[] OldBytes; }

        private const string FilePattern = @"^(Managed/(Assembly-CSharp|FactionWars\.Rules)\.dll|resources\.assets|level\d{1,3}|sharedassets\d{1,3}\.assets)$";
        private const string RegionPattern = @"^(resources|sharedassets\d{1,3})\.assets\.resS$";
        /// <summary>자체 시험용: N번째 항목을 바꾼 뒤 일부러 실패하거나 강제 종료 (0 이면 안 씀)</summary>
        public int FailAfter, InterruptAfter;

        private Dictionary<string, object> _m;
        private Dictionary<string, object> M => _m ?? (_m = Json(Path.Combine(Pkg, "manifest.json")));
        private string Data => Path.Combine(Root, "Iron Rebellion_Data");
        private string Backup => Path.Combine(Data, Regex.IsMatch(Str(M, "backup_folder") ?? "", @"^KoreanPatchBackup-\d{1,12}$") ? Str(M, "backup_folder") : throw new PatchError("잘못된 백업 경로입니다."));
        private string Journal => Path.Combine(Backup, "writing.txt");   // 구간을 쓰는 동안에만 있는 표시
        private string Saved(Item i) => Inside(Backup, i.Region ? "regions/" + i.Name.Replace('@', '-') + ".bin" : i.Name);

        public override string[] Processes => new[] { "Iron Rebellion" };
        public override string WriteDir => Data;
        public override IEnumerable<string> WriteDirs => new[] { Data, Path.Combine(Data, "Managed") };
        public override bool LooksLikeGame(string root) => File.Exists(Path.Combine(root, @"Iron Rebellion_Data\Managed\FactionWars.Rules.dll"));
        public override string PackageVersion => Regex.IsMatch(Str(M, "patch_version") ?? "", @"^\d+\.\d+\.\d+$") ? Str(M, "patch_version") : throw new PatchError("패치 버전 정보가 올바르지 않습니다.");

        private List<Item> Items()
        {
            if (Str(M, "format") != "ironrebellion-pc-v1") throw new PatchError("지원하지 않는 패치 형식입니다. 런처를 최신 버전으로 바꿔 주세요.");
            var list = new List<Item>();
            foreach (var key in new[] { "files", "regions" })
                foreach (var f in ((object[])M[key]).Cast<Dictionary<string, object>>())
                {
                    var path = Str(f, "path"); bool region = key == "regions";
                    if (!Regex.IsMatch(path ?? "", region ? RegionPattern : FilePattern)) throw new PatchError("패키지 파일 경로가 올바르지 않습니다.");
                    var i = new Item
                    {
                        Name = path, Target = Inside(Data, path), Original = Lower(Str(f, "original")), Patched = Lower(Str(f, "patched")),
                        Size = Convert.ToInt64(f["size"]), Ops = (object[])f["ops"],
                    };
                    i.PatchedSize = i.Size;
                    if (region) { i.Offset = Convert.ToInt64(f["offset"]); i.Name += "@" + i.Offset; if (i.Offset < 0 || i.Size <= 0 || i.Size > 64 << 20) throw new PatchError("패치 구간이 올바르지 않습니다."); }
                    else i.PatchedSize = Convert.ToInt64(f["patched_size"]);
                    i.Known = new HashSet<string>(((object[])f["previous"]).OfType<string>().Select(Lower)) { i.Original, i.Patched };
                    if (i.Known.Any(h => !Regex.IsMatch(h ?? "", "^[0-9a-f]{64}$"))) throw new PatchError("패치 정보의 검증값이 올바르지 않습니다.");
                    list.Add(i);
                }
            return list;
        }

        private static byte[] ReadRegion(Item i)
        {
            using (var f = new FileStream(i.Target, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (f.Length < i.Offset + i.Size) throw new PatchError("지원하지 않는 게임 파일입니다: " + Path.GetFileName(i.Target));
                f.Position = i.Offset; return ReadExact(f, (int)i.Size);
            }
        }

        private static byte[] ReadExact(Stream f, int size)
        {
            var b = new byte[size]; int k = 0, n;
            while (k < size && (n = f.Read(b, k, size - k)) > 0) k += n;
            if (k != size) throw new PatchError("파일을 끝까지 읽지 못했습니다.");
            return b;
        }

        private static void WriteRegion(Item i, byte[] b, string expected)
        {
            if (b.LongLength != i.Size) throw new PatchError("그림 구간의 크기가 다릅니다.");
            using (var f = new FileStream(i.Target, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) { f.Position = i.Offset; f.Write(b, 0, b.Length); f.Flush(true); }
            if (Hash.Bytes(ReadRegion(i)) != expected) throw new PatchError("교체 후 검증 실패: " + i.Name);
        }

        /// <summary>현재 내용의 해시. 구간을 쓰다가 꺼진 흔적(표시 파일)이 있고 원본 백업이 있으면 null (백업에서 다시 만들 수 있음).</summary>
        private string Current(Item i, Func<string, string> hash)
        {
            if (!File.Exists(i.Target)) throw new PatchError("게임 파일이 없습니다: " + i.Name);
            var h = i.Region ? Hash.Bytes(ReadRegion(i)) : hash(i.Target);
            if (i.Known.Contains(h)) return h;
            if (i.Region && File.Exists(Journal) && File.Exists(Saved(i))) return null;
            throw new PatchError($"지원하지 않는 게임 파일입니다: {Path.GetFileName(i.Target)}. 게임이 업데이트되었거나 다른 모드가 설치돼 있습니다. 이 한글패치는 Steam 빌드 {Str(M, "steam_build")}용입니다.");
        }

        public override Dictionary<string, object> Inspect()
        {
            try
            {
                var items = Items(); int patched = 0, original = 0; bool canRestore = true;
                foreach (var i in items)
                {
                    var h = Current(i, H);
                    if (h == i.Patched) patched++;
                    if (h == i.Original) original++; else if (!File.Exists(Saved(i))) canRestore = false;
                }
                if (patched == items.Count) return State("installed", PackageVersion, canRestore, canRestore ? null : "원본 백업이 없어 이 런처로는 복구할 수 없습니다. Steam 게임 파일 무결성 검사로 원본을 되돌릴 수 있습니다.");
                if (original == items.Count) return State("original", null, false, null);
                return State("mixed", "이전 버전", canRestore, "일부 파일만 바뀐 상태이거나 이전 버전 한글패치입니다. 설치하면 최신으로 맞춥니다.");
            }
            catch (PatchError ex) { return State("other", null, false, ex.Message); }
        }

        /// <summary>원본에 명령을 적용해 결과를 씀</summary>
        private void Build(Item i, string source, string output)
        {
            using (var a = File.OpenRead(source)) using (var p = File.OpenRead(Path.Combine(Pkg, "payload.bin"))) using (var w = File.Create(output))
            {
                byte[] Part(FileStream f, object at, object size)
                {
                    long o = Convert.ToInt64(at), n = Convert.ToInt64(size);
                    if (o < 0 || n < 0 || n > int.MaxValue || o > f.Length - n) throw new PatchError("차분 데이터가 올바르지 않습니다.");
                    f.Position = o; return ReadExact(f, (int)n);
                }
                var buf = new byte[1 << 20];
                foreach (object[] op in i.Ops)
                {
                    if ((string)op[0] == "c")
                    {
                        long o = Convert.ToInt64(op[1]), left = Convert.ToInt64(op[2]);
                        if (o < 0 || left < 0 || o > a.Length - left) throw new PatchError("차분 데이터가 올바르지 않습니다.");
                        a.Position = o;
                        while (left > 0) { int n = a.Read(buf, 0, (int)Math.Min(left, buf.Length)); if (n == 0) throw new PatchError("원본을 끝까지 읽지 못했습니다."); w.Write(buf, 0, n); left -= n; }
                    }
                    else if ((string)op[0] == "d")
                    {
                        var r = Bspatch.Apply(Part(a, op[1], op[2]), Part(p, op[3], op[4]));
                        if (r.LongLength != Convert.ToInt64(op[5])) throw new PatchError("차분 결과 길이가 올바르지 않습니다.");
                        w.Write(r, 0, r.Length);
                    }
                    else throw new PatchError("알 수 없는 패치 명령입니다.");
                    if (w.Length > i.PatchedSize) throw new PatchError("결과 파일 길이가 올바르지 않습니다.");
                }
                w.Flush(true);
            }
        }

        protected override string DoApply(string action, Action<string, double?> say)
        {
            bool install = action == "install";
            NotRunning();
            var items = Items(); var plans = new List<Plan>();
            if (install && Hash.File2(Path.Combine(Pkg, "payload.bin")) != Lower(Str(M, "payload_sha256"))) throw new PatchError("패치 데이터가 손상되었습니다. 런처를 다시 켜고 시도해 주세요.");
            // 지난 작업이 중간에 꺼져 남은 작업 폴더 정리 (원본은 백업 폴더에 따로 있음)
            foreach (var d in Directory.GetDirectories(Data, "KoreanPatchStage-*"))
                if ((new DirectoryInfo(d).Attributes & FileAttributes.ReparsePoint) == 0) try { Directory.Delete(d, true); } catch { }
            for (int k = 0; k < items.Count; k++)
            {
                var i = items[k]; say("게임 파일 확인: " + i.Name, 2 + k * 13.0 / items.Count);
                var cur = Current(i, Hash.File2);
                if (cur == (install ? i.Patched : i.Original)) continue;
                var saved = Saved(i);
                if (File.Exists(saved) && Hash.File2(saved) != i.Original)
                {
                    // 백업하다 꺼진 파일일 수 있음. 게임 파일이 원본이면 다시 백업하고, 아니면 멈춤
                    if (cur != i.Original) throw new PatchError($"원본 백업이 손상되었습니다: {i.Name}. Steam 게임 파일 무결성 검사로 원본을 되돌린 뒤 다시 설치해 주세요.");
                    File.Delete(saved);
                }
                if (!File.Exists(saved) && cur != i.Original) throw new PatchError($"원본 백업이 없습니다: {i.Name}. Steam 게임 파일 무결성 검사로 원본을 되돌려 주세요.");
                plans.Add(new Plan { I = i, Cur = cur });
            }
            if (plans.Count == 0) { if (!install) DropBackup(items); return install ? "이미 최신 한글패치가 설치되어 있습니다. 파일 검증을 마쳤습니다." : "이미 원본 상태입니다."; }

            long need = plans.Sum(p => Math.Max(p.I.Size, p.I.PatchedSize) + (File.Exists(Saved(p.I)) ? 0 : p.I.Size)) + (200L << 20);
            var free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(Data))).AvailableFreeSpace;
            if (free < need) throw new PatchError($"게임이 설치된 드라이브의 여유 공간이 부족합니다. {need / 1073741824.0:0.0}GB가 필요하고 지금은 {free / 1073741824.0:0.0}GB 남아 있습니다.");

            var stage = Path.Combine(Data, "KoreanPatchStage-" + Guid.NewGuid().ToString("N").Substring(0, 12));
            Directory.CreateDirectory(stage);
            var applied = new List<Plan>(); bool rollbackFailed = false;
            try
            {
                long total = plans.Sum(p => p.I.Size), done = 0;
                for (int k = 0; k < plans.Count; k++)
                {
                    var p = plans[k]; var i = p.I; var saved = Saved(i); var want = install ? i.Patched : i.Original;
                    say("원본 백업 · 결과 파일 준비: " + i.Name, 15 + done * 65.0 / total); done += i.Size;
                    if (!File.Exists(saved))
                    {
                        if (!i.Region) CopyVerified(i.Target, saved, i.Original);
                        else
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(saved)); File.WriteAllBytes(saved, ReadRegion(i));
                            if (Hash.File2(saved) != i.Original) throw new PatchError("원본 백업 검증 실패: " + i.Name);
                        }
                    }
                    p.Ready = Path.Combine(stage, k + ".new"); p.Old = Path.Combine(stage, k + ".old");
                    if (install) Build(i, saved, p.Ready); else File.Copy(saved, p.Ready);
                    if (Hash.File2(p.Ready) != want) throw new PatchError("완성 파일 검증 실패: " + i.Name);
                }
                NotRunning();
                for (int k = 0; k < plans.Count; k++)
                {
                    var p = plans[k]; var i = p.I; var want = install ? i.Patched : i.Original;
                    say("파일 적용: " + i.Name, 80 + k * 18.0 / plans.Count);
                    if (Current(i, Hash.File2) != p.Cur) throw new PatchError("교체 직전에 게임 파일이 변경되었습니다: " + i.Name);
                    if (i.Region)
                    {
                        p.OldBytes = ReadRegion(i);
                        if (!File.Exists(Journal)) File.WriteAllText(Journal, "그림 구간을 바꾸는 중입니다. 작업이 끝나면 자동으로 지워집니다.");
                        applied.Add(p); WriteRegion(i, File.ReadAllBytes(p.Ready), want);
                    }
                    else
                    {
                        applied.Add(p); File.Replace(p.Ready, i.Target, p.Old, true);   // 같은 드라이브에서 한 번에 바꿔치기, 이전 파일은 작업 폴더로
                        if (Hash.File2(i.Target) != want) throw new PatchError("교체 후 검증 실패: " + i.Name);
                    }
                    if (FailAfter == k + 1) throw new PatchError("시험: 적용 중 실패");
                    if (InterruptAfter == k + 1) System.Diagnostics.Process.GetCurrentProcess().Kill();
                }
                if (File.Exists(Journal)) File.Delete(Journal);
            }
            catch (Exception ex)
            {
                foreach (var p in applied)
                    try
                    {
                        if (p.I.Region) WriteRegion(p.I, p.OldBytes, Hash.Bytes(p.OldBytes));
                        else if (File.Exists(p.Old)) { File.Replace(p.Old, p.I.Target, null, true); if (Hash.File2(p.I.Target) != p.Cur) rollbackFailed = true; }
                    }
                    catch { rollbackFailed = true; }
                if (!rollbackFailed && plans.All(p => p.Cur != null)) try { File.Delete(Journal); } catch { }
                if (rollbackFailed) throw new PatchError(ex.Message + " · 일부 파일을 되돌리지 못했습니다. 게임을 종료한 상태에서 원본 복구를 다시 눌러 주세요.");
                throw;
            }
            finally { try { Directory.Delete(stage, true); } catch { } }
            if (!install) DropBackup(items);
            return install ? $"한글패치 v{PackageVersion} 설치 완료 · 게임을 실행하면 바로 한글로 나옵니다." : "원본 복구 완료 · 저장 데이터는 그대로입니다.";
        }

        /// <summary>모든 파일이 원본으로 확인된 뒤, 이 패치가 만든 백업만 지움 (약 1.3GB)</summary>
        private void DropBackup(List<Item> items)
        {
            try
            {
                foreach (var i in items) if (File.Exists(Saved(i))) File.Delete(Saved(i));
                if (File.Exists(Journal)) File.Delete(Journal);
                foreach (var d in new[] { Path.Combine(Backup, "regions"), Path.Combine(Backup, "Managed"), Backup })
                    if (Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
