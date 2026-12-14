using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Zecole.Launcher.Quest;

namespace Zecole.Launcher.Pc
{
    /// <summary>
    /// 사용자가 직접 지정한 PC 게임 폴더 (자동으로 못 찾거나 여러 곳에 설치한 경우).
    /// %LOCALAPPDATA%\Zecole\Launcher\game-folders.json 에 엔진별로 저장하고, 상태 확인·설치·복구·게임 실행이 모두 이 값을 먼저 씀.
    /// </summary>
    internal static class GameFolders
    {
        private static string PathFile => Path.Combine(Program.DataDir, "game-folders.json");
        private static readonly object Gate = new object();

        private static Dictionary<string, object> Load()
        {
            try { if (File.Exists(PathFile)) return Bridge.Json.DeserializeObject(File.ReadAllText(PathFile, Encoding.UTF8)) as Dictionary<string, object> ?? new Dictionary<string, object>(); }
            catch (Exception ex) { Log.Error("game-folders", ex); }
            return new Dictionary<string, object>();
        }

        public static string Get(string engine) { lock (Gate) return Load().TryGetValue(engine, out var v) ? v as string : null; }

        /// <summary>path 가 null 이면 지정을 지우고 자동 찾기로 돌아감</summary>
        public static void Set(string engine, string path)
        {
            lock (Gate)
            {
                var d = Load();
                if (path == null) d.Remove(engine); else d[engine] = path;
                var tmp = PathFile + ".tmp";
                File.WriteAllText(tmp, Bridge.Json.Serialize(d), new UTF8Encoding(false));
                if (File.Exists(PathFile)) File.Replace(tmp, PathFile, null); else File.Move(tmp, PathFile);
            }
        }

        public static bool IsGame(string engine, string path)
        {
            try { return Directory.Exists(path) && PcPatch.Create(engine, path, null).LooksLikeGame(path); } catch { return false; }
        }

        /// <summary>
        /// 고른 폴더에서 실제 게임 폴더를 찾음. 게임 안쪽 폴더(예: TF2VR)나 바로 위 폴더(예: EA Games)를 골라도 알아서 맞춤.
        /// 바로 아래에 같은 게임이 여러 개면 정할 수 없으므로 다시 고르게 함.
        /// </summary>
        public static string Resolve(string engine, string picked)
        {
            picked = Path.GetFullPath(picked);
            string hit = null;
            var up = new DirectoryInfo(picked);
            for (int i = 0; i < 4 && up != null && hit == null; i++, up = up.Parent) if (IsGame(engine, up.FullName)) hit = up.FullName;
            if (hit == null)
            {
                string[] subs; try { subs = Directory.GetDirectories(picked); } catch { subs = new string[0]; }
                var found = subs.Where(s => IsGame(engine, s)).ToList();
                if (found.Count > 1) throw new PatchError("이 폴더 안에 같은 게임이 여러 개 있습니다. 사용할 게임 폴더를 직접 골라 주세요.");
                hit = found.FirstOrDefault();
            }
            if (hit == null) throw new PatchError("고른 폴더에서 이 게임을 찾지 못했습니다. 게임 실행 파일이 들어 있는 폴더를 골라 주세요.");
            hit = GameLocator.Norm(hit);
            // 설치 단계(관리자 작업)가 바로가기 폴더를 거부하므로 고를 때 미리 알려 줌
            if ((new DirectoryInfo(hit).Attributes & FileAttributes.ReparsePoint) != 0) throw new PatchError("바로가기(연결) 폴더입니다. 게임이 실제로 들어 있는 폴더를 골라 주세요.");
            return hit;
        }
    }

    /// <summary>Windows 기본 폴더 선택 창 (탐색기와 같은 모양, 주소 붙여넣기 가능)</summary>
    internal static class FolderPicker
    {
        /// <returns>고른 폴더. 취소하면 null</returns>
        public static string Show(IntPtr owner, string title, string start)
        {
            var d = (IFileOpenDialog)new FileOpenDialogRcw();
            try
            {
                d.GetOptions(out var opt);
                d.SetOptions(opt | 0x20 | 0x40 | 0x800);   // 폴더 선택 · 실제 폴더만 · 있는 경로만
                d.SetTitle(title); d.SetOkButtonLabel("이 폴더 사용");
                if (start != null && Directory.Exists(start))
                {
                    var iid = typeof(IShellItem).GUID;
                    if (SHCreateItemFromParsingName(start, IntPtr.Zero, ref iid, out var item) == 0) d.SetFolder(item);
                }
                int hr = d.Show(owner);
                if (hr == unchecked((int)0x800704C7)) return null;   // 취소
                Marshal.ThrowExceptionForHR(hr);
                d.GetResult(out var r); r.GetDisplayName(0x80058000, out var path);
                return path;
            }
            finally { Marshal.ReleaseComObject(d); }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHCreateItemFromParsingName(string path, IntPtr bc, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IShellItem item);

        [ComImport, Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")] private class FileOpenDialogRcw { }

        [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr bc, ref Guid bhid, ref Guid iid, out IntPtr ppv);
            void GetParent(out IShellItem parent);
            void GetDisplayName(uint sigdn, [MarshalAs(UnmanagedType.LPWStr)] out string name);
            void GetAttributes(uint mask, out uint attributes);
            void Compare(IShellItem other, uint hint, out int order);
        }

        // 함수 순서는 Windows 정의(IModalWindow → IFileDialog)와 같아야 함
        [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileOpenDialog
        {
            [PreserveSig] int Show(IntPtr owner);
            void SetFileTypes(uint count, IntPtr specs);
            void SetFileTypeIndex(uint index);
            void GetFileTypeIndex(out uint index);
            void Advise(IntPtr events, out uint cookie);
            void Unadvise(uint cookie);
            void SetOptions(uint options);
            void GetOptions(out uint options);
            void SetDefaultFolder(IShellItem item);
            void SetFolder(IShellItem item);
            void GetFolder(out IShellItem item);
            void GetCurrentSelection(out IShellItem item);
            void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
            void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
            void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
            void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
            void GetResult(out IShellItem item);
        }
    }
}
