using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Zecole.Launcher.Quest;

namespace Zecole.Launcher.Pc
{
    /// <summary>
    /// BattleGroupVR2 새 방식(loader-v1, 패치 2.0.0 이상).
    /// 게임 파일을 바꾸지 않고 게임 폴더에 번역 파일만 추가함. 게임을 켤 때 메모리에서 번역을 입히므로 게임이 업데이트돼도 남음.
    /// 이전 방식(파일 12개 교체, 1.x)이 설치돼 있으면 원본으로 되돌린 뒤 옮겨 옴.
    /// </summary>
    internal sealed class BattleGroupLoader : PcPatch
    {
        private const string Starter = "winhttp.dll", Config = "doorstop_config.ini", Folder = "ZecoleKorean";
        private const string Record = Folder + "/manifest.json", RunLog = Folder + "/기록.txt";
        private static readonly Regex Allowed = new Regex(@"^(winhttp\.dll|doorstop_config\.ini|ZecoleKorean/([A-Za-z0-9_-][A-Za-z0-9_.-]*/)*[A-Za-z0-9_-][A-Za-z0-9_.-]*)$");
        private static readonly Regex Sha = new Regex("^[0-9a-f]{64}$");
        private static readonly Regex LegacyPath = new Regex(@"^(resources\.assets|level[0-9]|Managed/Assembly-CSharp\.dll)$");

        /// <summary>자체 시험용: N번째 변경 뒤 실패 (0이면 사용 안 함)</summary>
        internal int FailAfter;

        private Dictionary<string, object> _m;
        private Dictionary<string, object> M => _m ?? (_m = Json(Path.Combine(Pkg, "manifest.json")));
        private string DataDir => Path.Combine(Root, "BattleGroupVR2_Data");

        /// <summary>패키지가 새 방식인지 (패키지를 아직 받지 않았으면 아님)</summary>
        public static bool IsPackage(string pkg)
        {
            var f = pkg == null ? null : Path.Combine(pkg, "manifest.json");
            return f != null && File.Exists(f) && Str(Json(f), "format") == "loader-v1";
        }

        public override string[] Processes => new[] { "BattleGroupVR2" };
        public override string WriteDir => Root;
        public override IEnumerable<string> WriteDirs => new[] { Root, DataDir };
        public override bool LooksLikeGame(string root) => File.Exists(Path.Combine(root, @"BattleGroupVR2_Data\Managed\Assembly-CSharp.dll"));
        public override string PackageVersion => Str(M, "version");

        // ── 패키지·설치 기록 읽기 ──
        private static Dictionary<string, string> FileList(Dictionary<string, object> m)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in ((m.TryGetValue("files", out var v) ? v as object[] : null) ?? new object[0]).OfType<Dictionary<string, object>>())
            {
                string p = Str(f, "path"), h = Str(f, "sha256");
                if (p == null || !Allowed.IsMatch(p) || p.Contains("..") || h == null || !Sha.IsMatch(h) || string.Equals(p, Record, StringComparison.OrdinalIgnoreCase)) throw new PatchError("패키지 파일 정보가 올바르지 않습니다.");
                d.Add(p, h);
            }
            return d;
        }

        private Dictionary<string, string> PackageFiles()
        {
            if (!Regex.IsMatch(PackageVersion ?? "", @"^\d+\.\d+\.\d+$")) throw new PatchError("패치 버전 정보가 올바르지 않습니다.");
            var d = FileList(M);
            if (!d.ContainsKey(Starter) || !d.ContainsKey(Config)) throw new PatchError("패치 데이터 구성이 예상과 다릅니다.");
            return d;
        }

        /// <summary>게임 폴더에 남긴 설치 기록. 없거나 읽을 수 없으면 null</summary>
        private (string version, Dictionary<string, string> files)? Installed()
        {
            var p = Inside(Root, Record);
            if (!File.Exists(p)) return null;
            try
            {
                var m = Json(p); var v = Str(m, "version");
                return (v != null && Regex.IsMatch(v, @"^\d+\.\d+\.\d+$") ? v : null, FileList(m));
            }
            catch { return null; }
        }

        private string Current(string path) { var t = Inside(Root, path); return File.Exists(t) ? H(t) : null; }

        /// <summary>시작 파일 두 개는 다른 모드도 쓰는 이름이라, 우리가 넣은 것일 때만 바꾸거나 지움</summary>
        private bool Ours(string path, string hash, Dictionary<string, string> pkg, Dictionary<string, string> old)
        {
            if (hash == null || (pkg.TryGetValue(path, out var a) && a == hash) || (old != null && old.TryGetValue(path, out var b) && b == hash)) return true;
            return path == Config && Regex.IsMatch(File.ReadAllText(Inside(Root, path)), @"^\s*target_assembly\s*=\s*ZecoleKorean\\", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        }

        private void NoOtherMod(Dictionary<string, string> pkg, Dictionary<string, string> old)
        {
            foreach (var s in new[] { Starter, Config })
                if (!Ours(s, Current(s), pkg, old)) throw new PatchError($"다른 모드가 쓰는 시작 파일이 게임 폴더에 있습니다: {s}. 그 모드를 제거한 뒤 다시 시도해 주세요.");
        }

        // ── 이전 방식(파일 교체) ──
        private sealed class Old { public string Path, Target, Current, Original, Backup, Version; }

        /// <summary>이전 방식 한글패치가 바꿔 둔 게임 파일 목록. Backup 이 null 이면 원본 백업이 없음</summary>
        private List<Old> LegacyPatched()
        {
            var known = new Dictionary<string, List<(string original, string folder, string version)>>();
            foreach (var l in ((object[])M["legacy"]).Cast<Dictionary<string, object>>())
            {
                string folder = Str(l, "backupFolder"), version = Str(l, "version");
                if (folder == null || !Regex.IsMatch(folder, @"^KoreanPatchBackup-v[0-9]{1,6}$")) throw new PatchError("잘못된 백업 경로입니다.");
                foreach (var f in ((object[])l["files"]).Cast<Dictionary<string, object>>())
                {
                    string p = Str(f, "path"), o = Str(f, "original"), h = Str(f, "patched");
                    if (p == null || !LegacyPath.IsMatch(p) || o == null || h == null || !Sha.IsMatch(o) || !Sha.IsMatch(h)) throw new PatchError("이전 버전 정보가 올바르지 않습니다.");
                    var k = p + "|" + h;
                    if (!known.TryGetValue(k, out var list)) known[k] = list = new List<(string, string, string)>();
                    list.Add((o, folder, version));
                }
            }
            var found = new List<Old>();
            foreach (var p in known.Keys.Select(k => k.Split('|')[0]).Distinct())
            {
                var t = Inside(DataDir, p);
                if (!File.Exists(t)) throw new PatchError("게임 파일이 없습니다: " + Path.GetFileName(p));
                var h = H(t);
                if (!known.TryGetValue(p + "|" + h, out var list)) continue;
                var x = new Old { Path = p, Target = t, Current = h, Original = list[0].original, Version = list[list.Count - 1].version };
                foreach (var c in list)
                {
                    var b = Inside(Path.Combine(DataDir, c.folder), Path.GetFileName(p));
                    if (c.original == x.Original && File.Exists(b) && H(b) == x.Original) { x.Backup = b; break; }
                }
                found.Add(x);
            }
            return found;
        }

        // ── 상태 ──
        private bool KnownGame()
        {
            var h = H(Path.Combine(DataDir, @"Managed\Assembly-CSharp.dll"));
            return ((M.TryGetValue("knownBuilds", out var v) ? v as object[] : null) ?? new object[0]).OfType<Dictionary<string, object>>().Any(b => Str(b, "assembly") == h);
        }

        private string RunProblem()
        {
            try
            {
                var p = Inside(Root, RunLog);
                if (!File.Exists(p) || new FileInfo(p).Length > 4 * 1024 * 1024) return null;
                var t = File.ReadAllText(p, Encoding.UTF8);
                if (t.Contains("시작 실패, 번역 없이")) return "마지막 실행에서 번역을 적용하지 못했습니다. 게임이 크게 바뀐 것으로 보입니다. 새 한글패치가 나오면 업데이트해 주세요.";
                if (t.Contains("경고: ")) return "이번 게임 버전에서는 일부 문구가 영어로 나올 수 있습니다. 새 한글패치가 나오면 업데이트해 주세요.";
            }
            catch { }
            return null;
        }

        public override Dictionary<string, object> Inspect()
        {
            try
            {
                var pkg = PackageFiles(); var rec = Installed(); var old = LegacyPatched();
                NoOtherMod(pkg, rec?.files);
                if (old.Count > 0)
                    return State("mixed", old[0].Version, old.All(x => x.Backup != null), old.All(x => x.Backup != null)
                        ? "이전 방식의 한글패치가 설치돼 있습니다. 업데이트하면 게임 파일을 원본으로 되돌리고, 게임이 업데이트돼도 남는 새 방식으로 바꿉니다."
                        : "이전 방식의 한글패치가 있지만 원본 백업이 없습니다. Steam 게임 파일 무결성 검사를 한 뒤 다시 설치해 주세요.");
                int same = pkg.Count(f => Current(f.Key) == f.Value), present = pkg.Count(f => Current(f.Key) != null);
                bool recorded = rec != null && rec.Value.version == PackageVersion;
                if (same == pkg.Count && recorded)
                    return State("installed", PackageVersion, true, RunProblem() ?? (KnownGame() ? null
                        : "게임 버전이 이 한글패치를 만들 때와 다릅니다. 기존 번역은 유지되고, 바뀌거나 새로 생긴 문구만 영어로 나올 수 있습니다."));
                if (present == 0 && rec == null)
                    return State("original", null, false, KnownGame() ? null : "게임 버전이 이 한글패치를 만들 때와 다릅니다. 설치할 수 있지만 바뀌거나 새로 생긴 문구는 영어로 나올 수 있습니다.");
                return State("mixed", rec?.version != PackageVersion ? rec?.version ?? "이전 버전" : "이전 버전", true, "이전 버전이거나 번역 파일 일부가 바뀐 상태입니다. 설치하면 최신으로 맞춥니다.");
            }
            catch (PatchError ex) { return State("other", null, false, ex.Message); }
        }

        // ── 설치·복구 ──
        protected override string DoApply(string action, Action<string, double?> say)
        {
            NotRunning();
            say("게임 파일 확인 중…", 5);
            var pkg = PackageFiles(); var rec = Installed(); var old = LegacyPatched();
            NoOtherMod(pkg, rec?.files);
            var lost = old.FirstOrDefault(x => x.Backup == null);
            if (lost != null) throw new PatchError($"원본 백업이 없습니다: {Path.GetFileName(lost.Path)}. Steam 게임 파일 무결성 검사로 원본을 되돌린 뒤 다시 시도해 주세요.");

            bool install = action == "install";
            if (install)
                foreach (var f in pkg)
                {
                    var s = Inside(Path.Combine(Pkg, "payload"), f.Key);
                    if (!File.Exists(s) || Hash.File2(s) != f.Value) throw new PatchError("패치 데이터가 손상되었습니다: " + f.Key);
                }

            var stage = Path.Combine(DataDir, "KoreanPatchStage-" + Guid.NewGuid().ToString("N").Substring(0, 12));
            Directory.CreateDirectory(stage);
            var undo = new List<(string target, string saved, string hash)>();
            bool rollbackFailed = false; int changes = 0;

            // 바꾸기 전 파일을 보관하고 되돌리기 목록에 넣음
            void Keep(string target)
            {
                string saved = null, hash = null;
                if (File.Exists(target)) { hash = Hash.File2(target); saved = Path.Combine(stage, undo.Count.ToString()); CopyVerified(target, saved, hash); }
                undo.Add((target, saved, hash));
            }
            void Step() { if (++changes == FailAfter) throw new PatchError("자체 시험: 일부러 실패시킴"); }
            void Put(string source, string rel, string hash)
            {
                var t = Inside(Root, rel);
                if (File.Exists(t) && Hash.File2(t) == hash) return;
                Keep(t); Directory.CreateDirectory(Path.GetDirectoryName(t)); ReplaceVerified(source, t, hash); Step();
            }
            void Drop(string rel)
            {
                var t = Inside(Root, rel);
                if (!File.Exists(t)) return;
                Keep(t); File.Delete(t); Step();
            }

            try
            {
                // 시작 파일을 가장 먼저 빼고 가장 나중에 넣음 → 중간에 꺼져도 반쯤 설치된 번역이 게임에서 실행되지 않음
                bool starterSame = install && Current(Starter) == pkg[Starter] && rec?.version == PackageVersion && pkg.All(f => Current(f.Key) == f.Value);
                if (!starterSame) Drop(Starter);

                for (int i = 0; i < old.Count; i++)
                {
                    var x = old[i];
                    say("이전 방식 파일을 원본으로 되돌리는 중: " + Path.GetFileName(x.Path), 10 + i * 45.0 / old.Count);
                    if (Hash.File2(x.Target) != x.Current) throw new PatchError("작업 중에 게임 파일이 변경되었습니다: " + Path.GetFileName(x.Path));
                    Keep(x.Target); ReplaceVerified(x.Backup, x.Target, x.Original); Step();
                }

                if (install)
                {
                    say("번역 파일 넣는 중…", 60);
                    foreach (var p in (rec?.files.Keys ?? Enumerable.Empty<string>()).Where(p => !pkg.ContainsKey(p)).ToList()) Drop(p);   // 새 버전에서 빠진 파일
                    Drop(RunLog);
                    foreach (var f in pkg.Where(f => !string.Equals(f.Key, Starter, StringComparison.OrdinalIgnoreCase))) Put(Inside(Path.Combine(Pkg, "payload"), f.Key), f.Key, f.Value);
                    var note = Path.Combine(stage, "record.json");
                    File.WriteAllText(note, Bridge.Json.Serialize(new Dictionary<string, object>
                    {
                        ["version"] = PackageVersion,
                        ["files"] = pkg.Select(f => new Dictionary<string, object> { ["path"] = f.Key, ["sha256"] = f.Value }).ToArray(),
                    }), new UTF8Encoding(false));
                    Put(note, Record, Hash.File2(note));
                    NotRunning();
                    Put(Inside(Path.Combine(Pkg, "payload"), Starter), Starter, pkg[Starter]);
                    say("설치 결과 확인 중…", 95);
                    var bad = pkg.FirstOrDefault(f => Hash.File2(Inside(Root, f.Key)) != f.Value).Key;
                    if (bad != null) throw new PatchError("설치 결과 확인 실패: " + bad);
                }
                else
                {
                    say("번역 파일 빼는 중…", 60);
                    foreach (var p in pkg.Keys.Concat(rec?.files.Keys ?? Enumerable.Empty<string>()).Concat(new[] { RunLog, Record }).Distinct(StringComparer.OrdinalIgnoreCase).ToList()) Drop(p);
                }
            }
            catch (Exception ex)
            {
                foreach (var (target, saved, hash) in Enumerable.Reverse(undo))
                    try
                    {
                        if (saved == null) { if (File.Exists(target)) File.Delete(target); }
                        else { Directory.CreateDirectory(Path.GetDirectoryName(target)); if (!File.Exists(target) || Hash.File2(target) != hash) ReplaceVerified(saved, target, hash); }
                    }
                    catch { rollbackFailed = true; }
                if (rollbackFailed) throw new PatchError(ex.Message + " · 일부 파일을 되돌리지 못했습니다. 작업 직전 파일을 보존했습니다: " + stage);
                throw;
            }
            finally
            {
                if (!rollbackFailed) try { Directory.Delete(stage, true); } catch { }
                try { RemoveEmpty(Path.Combine(Root, Folder)); } catch { }
            }
            if (!install) return changes == 0 ? "이미 원본 상태입니다." : "한글패치를 빼고 원본 상태로 되돌렸습니다.";
            return changes == 0 ? "이미 최신 한글패치가 설치되어 있습니다. 파일 검증을 마쳤습니다." : $"한국어 패치 v{PackageVersion} 적용 및 검증이 완료되었습니다.";
        }

        /// <summary>빈 폴더만 지움. 사용자가 넣은 파일이 있으면 그대로 둠</summary>
        private static void RemoveEmpty(string dir)
        {
            if (!Directory.Exists(dir) || (new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0) return;
            foreach (var d in Directory.GetDirectories(dir)) RemoveEmpty(d);
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
    }
}
