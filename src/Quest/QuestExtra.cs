using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Zecole.Launcher.Quest
{
    /// <summary>
    /// 형식 3: OBB 말고도 게임이 기기에 풀어 둔 파일 하나(IL2CPP 코드 문구)를 함께 바꿈 (Iron Rebellion).
    ///  - 원본은 설치된 게임 APK 안에 그대로 있으므로 따로 백업하지 않고, 복구할 때 APK 에서 꺼내 해시를 확인해 씀.
    ///  - 파일 소유자·권한이 바뀌면 게임이 못 읽을 수 있어, 새 파일로 바꾸지 않고 내용만 덮어씀.
    ///  - 덮어쓰는 도중 끊기면 extra-transaction.json 이 writing 으로 남아, 다음 실행에서 이어서 처리함.
    /// </summary>
    internal sealed partial class QuestEngine
    {
        private string ExtraJournal => Path.Combine(Work, "extra-transaction.json");

        private bool ExtraInterrupted()
        {
            try { return File.Exists(ExtraJournal) && G(ReadJson(ExtraJournal), "phase") == "writing"; } catch { return false; }
        }

        /// <summary>source / target / previous / missing / interrupted / unknown (추가 파일이 없는 패치는 null)</summary>
        public string ExtraState()
        {
            if (_p.Extra == null) return null;
            var h = _adb.Hash(_p.ES("path"), true);
            if (h == null) return "missing";
            if (h == _p.ES("source_sha256")) return "source";
            if (h == _p.ES("target_sha256")) return "target";
            if (_p.Extra.TryGetValue("compatible_previous", out var cp) && cp is Dictionary<string, object> d && d.ContainsKey(h)) return "previous";
            return ExtraInterrupted() ? "interrupted" : "unknown";
        }

        /// <summary>다른 파일을 건드리기 전에 확인</summary>
        private void ExtraCheck(string action)
        {
            var s = ExtraState();
            if (s == "missing" && action == "install") throw new PatchError(ExtraMissing);
            if (s == "unknown") throw new PatchError("게임의 문구 파일이 알 수 없는 상태입니다. 다른 수정본을 쓰고 있다면 변경하지 않습니다.");
        }
        public const string ExtraMissing = "게임을 한 번도 실행하지 않아 바꿀 문구 파일이 아직 없습니다. Quest에서 게임을 켜 첫 화면까지 들어간 뒤 종료하고 다시 설치해 주세요.";

        private void Raw(string command) => _adb.Run(new[] { "shell", command }, _adb.BulkTimeout(300));

        private void ApplyExtra(string action)
        {
            if (_p.Extra == null) return;
            var state = ExtraState();
            bool install = action == "install";
            if (state == (install ? "target" : "source") || (state == "missing" && !install)) return;
            ExtraCheck(action);
            Say(install ? "게임 문구 파일을 준비합니다…" : "게임 문구 파일을 원본으로 되돌립니다…");
            string dst = _p.ES("path"), src = _p.ES("source_sha256"), want = install ? _p.ES("target_sha256") : src;
            var apk = _adb.Shell("pm", "path", _p.S("package")).output.Trim();
            if (!Regex.IsMatch(apk, @"^package:/data/app/[A-Za-z0-9_.~=/+-]+\.apk$")) throw new PatchError("게임 APK 위치를 확인하지 못했습니다.");
            var tmp = "/data/local/tmp/zecole-extra-" + Guid.NewGuid().ToString("N").Substring(0, 12);
            var dir = Path.Combine(Work, "extra");
            try
            {
                Raw($"unzip -p '{apk.Substring(8)}' '{_p.ES("apk_entry")}' > {tmp}");
                if (_adb.Hash(tmp) != src) throw new PatchError("게임 APK에서 꺼낸 원본 문구 파일이 검증된 것과 다릅니다. 변경하지 않습니다.");
                if (install)
                {
                    Directory.CreateDirectory(dir);
                    string o = Path.Combine(dir, "original.dat"), n = Path.Combine(dir, "korean.dat");
                    _adb.Run(new[] { "pull", tmp, o }, _adb.BulkTimeout(300));
                    File.WriteAllBytes(n, BuildExtra(_p, File.ReadAllBytes(o)));
                    _adb.Run(new[] { "push", n, tmp }, _adb.BulkTimeout(300));
                    if (_adb.Hash(tmp) != want) throw new PatchError("전송한 문구 파일 검증에 실패했습니다. 게임 파일은 바꾸지 않았습니다.");
                }
                Stopped();
                var j = new Dictionary<string, object> { ["path"] = dst, ["action"] = action, ["after_sha256"] = want, ["phase"] = "writing", ["updated_at"] = Now() };
                AtomicJson(ExtraJournal, j);
                Raw($"cat {tmp} > '{dst}' && sync");
                if (_adb.Hash(dst) != want) throw new PatchError("문구 파일을 바꾼 뒤 확인에 실패했습니다. 다시 설치하거나 원본 복구를 눌러 주세요.");
                j["phase"] = "complete"; j["updated_at"] = Now(); AtomicJson(ExtraJournal, j);
            }
            finally
            {
                try { _adb.Shell(30, false, "rm", "-f", tmp); } catch { }
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
            }
        }

        /// <summary>원본 문구 파일 → 한글판 (기기 없이 자체 시험에서도 씀)</summary>
        public static byte[] BuildExtra(QuestPackage p, byte[] original)
        {
            if (Hash.Bytes(original) != p.ES("source_sha256")) throw new PatchError("원본 문구 파일이 검증된 것과 다릅니다.");
            var ms = new MemoryStream();
            using (var payload = File.OpenRead(p.PayloadPath))
                foreach (var op in p.ExtraOps)
                {
                    int off = Convert.ToInt32(op[3]), len = Convert.ToInt32(op[4]), n = Convert.ToInt32(op[5]);
                    var patch = new byte[n]; payload.Seek(Convert.ToInt64(op[1]), SeekOrigin.Begin); ReadExact(payload, patch, n);
                    var block = Bspatch.Apply(original.Skip(off).Take(len).ToArray(), patch);
                    if (block.Length != Convert.ToInt64(op[2]) || Hash.Bytes(block) != (string)op[6]) throw new PatchError("문구 파일 차분 결과가 다릅니다.");
                    ms.Write(block, 0, block.Length);
                }
            var r = ms.ToArray();
            if (Hash.Bytes(r) != p.ES("target_sha256")) throw new PatchError("만든 문구 파일이 검증본과 다릅니다.");
            return r;
        }
    }
}
