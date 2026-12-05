// ShieldGate 6.1 - nhan dien shortcut / script / autorun doc hai.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace ShieldGate
{
    internal sealed class LnkInfo
    {
        public string Target;
        public string Args;
        public string Icon;
        public string WorkDir;
    }

    internal sealed class CommandCheck
    {
        public bool High;
        public List<string> Reasons = new List<string>();
    }

    internal static class Detect
    {
        // Ten tep / duoi tep / mau nhan dien doc tu rules.json (Rules.Current).
        // Nho vay nguoi dung them mau moi ma khong phai build lai; xem AGENTS.md
        // dieu 8. Khong con hang so nhan dien nam trong tep nay.
        public static HashSet<string> DangerExes
        {
            get { return Rules.Current.DangerExes; }
        }

        public static HashSet<string> ScriptExts
        {
            get { return Rules.Current.ScriptScanExts; }
        }

        private static readonly Regex ArgsRe = new Regex(
            @"(-e:vbscript|-e:jscript|//e:vbscript|//e:jscript|\.vbs\b|\.vbe\b|\.jse?\b|mshta|https?://|powershell.*(-enc|-windowstyle\s+hidden|-w\s+hidden)|\bcmd(\.exe)?\s*/c\b)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AutorunRe = new Regex(@"\[autorun\]", RegexOptions.IgnoreCase);
        private static readonly Regex AutorunPayloadRe = new Regex(
            @"(open|shellexecute|action)\s*=.*(\.exe|\.vbs|\.vbe|\.bat|\.cmd|\.com|\.pif|\.scr|\.lnk|wscript|cscript|mshta|cmd|powershell)",
            RegexOptions.IgnoreCase);

        private static List<string> ScriptMarkers
        {
            get { return Rules.Current.ScriptMarkers; }
        }

        private static List<string[]> HighPatterns
        {
            get { return Rules.Current.HighPatterns; }
        }

        private static List<string[]> MedPatterns
        {
            get { return Rules.Current.MedPatterns; }
        }

        // Ten tep / hash / kich thuoc cua goi payload doc tu rules.json.
        public static HashSet<string> PayloadNames
        {
            get { return Rules.Current.PayloadNames; }
        }

        // Tep thuoc goi payload: ten da biet, hoac dung kich thuoc + hash cua mau.
        public static bool IsPayloadFile(string path)
        {
            try
            {
                FileInfo fi = new FileInfo(path);
                if (fi.Length > 10 * 1024 * 1024) return false;
                RulesData rules = Rules.Current;
                if (rules.IsPayloadName(fi.Name)) return true;
                foreach (long size in rules.PayloadSizes)
                    if (fi.Length == size)
                    {
                        string hash = Native.Sha256(path);
                        if (hash.Length > 0 && rules.IsPayloadHash(hash)) return true;
                        break;
                    }
            }
            catch { }
            return false;
        }

        // desktop.ini co CLSID bien thu muc thanh mot "shell folder" de gia dang thu muc
        // he thong (bieu tuong Documents/Internet Explorer) va giau noi dung ben trong.
        public static string DesktopIniClsid(string dir)
        {
            try
            {
                if (dir.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) dir = @"\\" + dir.Substring(8);
                else if (dir.StartsWith(@"\\?\", StringComparison.Ordinal)) dir = dir.Substring(4);
                string ini = Path.Combine(dir, "desktop.ini");
                if (!File.Exists(ini)) return "";
                byte[] buf = new byte[8192];
                int len;
                using (FileStream fs = new FileStream(ini, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    len = fs.Read(buf, 0, buf.Length);
                if (len <= 0) return "";
                // desktop.ini cua Windows la UTF-16; mot so virus ghi UTF-16 khong BOM.
                string text = Encoding.UTF8.GetString(buf, 0, len) + "\n" +
                              Encoding.Unicode.GetString(buf, 0, len & ~1);
                Match m = Regex.Match(text,
                    @"(?im)CLSID\s*=\s*(\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\})");
                return m.Success ? m.Groups[1].Value.ToLowerInvariant() : "";
            }
            catch { return ""; }
        }

        // Goi payload nam rai trong nhieu thu muc con (1\, 2\...).
        // Tra ve true khi thay cap tep dac trung hoac tep trung hash mau.
        public static bool HasPayloadBundle(string dir)
        {
            bool adback = false, linkdat = false, operaElf = false, icudtl = false;
            bool oddExe = false, dll = false, dat = false;
            int seen = 0;
            try
            {
                foreach (TreeItem t in Tree.Walk(dir, null, 600, 5))
                {
                    if (t.IsDir) continue;
                    if (++seen > 600) break;
                    string leaf = t.Name.ToLowerInvariant();
                    string ext = Path.GetExtension(leaf);
                    if (leaf == "adback.dat") adback = true;
                    else if (leaf == "link.dat") linkdat = true;
                    else if (leaf == "opera_elf.dll") operaElf = true;
                    else if (leaf == "icudtl.dat") icudtl = true;
                    if (ext == ".dll") dll = true;
                    else if (ext == ".dat") dat = true;
                    else if ((ext == ".exe" || ext == ".scr" || ext == ".com" || ext == ".pif")
                             && Regex.IsMatch(Path.GetFileNameWithoutExtension(leaf), @"^\d{1,3}$"))
                        oddExe = true;
                    if (IsPayloadFile(t.Path)) return true;
                }
            }
            catch { }
            if (adback && linkdat) return true;
            if (operaElf && icudtl) return true;
            return oddExe && dll && dat;
        }

        // Cham diem mot thu muc o goc o (hoac cap 1) xem co phai thu muc gia cua virus.
        public sealed class FolderCheck
        {
            public string Code = "";
            public bool Strong;
            public string Clsid = "";
            public bool Payload;
        }

        public static FolderCheck CheckFolder(string dir, string name)
        {
            FolderCheck c = new FolderCheck();
            bool misspelled = UsbRestore.IsMisspelledFolder(name);
            string clsid = DesktopIniClsid(dir);
            c.Clsid = clsid;

            bool payload = false;
            // Chi quet noi dung khi ten da dang ngo, de khong quet ca thu muc lon.
            if (misspelled || clsid.Length > 0) payload = HasPayloadBundle(dir);
            c.Payload = payload;

            if (payload)
            {
                c.Code = "payload-bundle";
                c.Strong = true;
                return c;
            }
            if (clsid.Length > 0 && misspelled)
            {
                c.Code = "fake-folder-clsid";
                c.Strong = true;
                return c;
            }
            if (clsid.Length > 0)
            {
                c.Code = "desktop-ini-clsid";
                c.Strong = false;
                return c;
            }
            if (misspelled)
            {
                c.Code = "lookalike-folder";
                c.Strong = false;
                return c;
            }
            return null;
        }

        // Ten tien trinh he thong: chay ngoai thu muc Windows la gia mao.
        public static HashSet<string> SystemNames
        {
            get { return Rules.Current.SystemNames; }
        }

        // Thu muc nguoi dung ghi duoc, noi virus hay tha tep chay.
        public static List<string> DropDirs()
        {
            List<string> dirs = new List<string>();
            string[] raw =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                System.IO.Path.GetTempPath(),
                Environment.GetEnvironmentVariable("PUBLIC")
            };
            foreach (string d in raw)
            {
                if (string.IsNullOrEmpty(d)) continue;
                string t = d.TrimEnd('\\');
                bool dup = false;
                foreach (string e in dirs)
                    if (string.Equals(e, t, StringComparison.OrdinalIgnoreCase)) dup = true;
                if (!dup && Directory.Exists(t)) dirs.Add(t);
            }
            return dirs;
        }

        // Chu ky phai xac minh duoc bang WinVerifyTrust, khong chi co blob chu ky.
        // Chu ky gia, bi thu hoi hoac chuoi tin cay dut deu tinh la khong ky.
        public static bool IsSigned(string path)
        {
            return Signature.Verify(path) == SignatureStatus.Signed;
        }

        private static string ExePathOf(string cmd)
        {
            string c = (cmd ?? "").Trim();
            if (c.Length == 0) return "";
            string p;
            if (c[0] == '"')
            {
                int e = c.IndexOf('"', 1);
                p = e > 1 ? c.Substring(1, e - 1) : c.Substring(1);
            }
            else
            {
                Match m = Regex.Match(c, @"^(.+?\.(exe|scr|com|pif))(\s|$)", RegexOptions.IgnoreCase);
                p = m.Success ? m.Groups[1].Value : c.Split(' ')[0];
            }
            return Environment.ExpandEnvironmentVariables(p.Trim());
        }

        // Đường dẫn nằm trong thư mục người dùng ghi được hoặc trên ổ rời. Dùng
        // cho mục khởi động: virus hay đặt dropper .bat/.exe ở %TEMP%, ProgramData
        // hoặc ngay trên USB để tự chạy lại sau khi tệp chính bị cách ly.
        public static bool IsUserWritablePath(string path)
        {
            try
            {
                string p = Environment.ExpandEnvironmentVariables((path ?? "").Trim().Trim('"', '\''));
                if (p.Length < 4) return false;
                string low = p.ToLowerInvariant();
                // Ứng dụng Store và lối tắt thực thi (WindowsApps) do Windows quản
                // lý: cài/gỡ qua Store, virus không thả dropper vào đây. Teams nằm
                // trong AppData\Local\Microsoft\WindowsApps nên từng bị xoá nhầm.
                if (low.IndexOf(@"\windowsapps\", StringComparison.Ordinal) >= 0) return false;
                if (p.Length > 2 && p[1] == ':')
                {
                    try
                    {
                        if (new DriveInfo(p.Substring(0, 1)).DriveType == DriveType.Removable)
                            return true;
                    }
                    catch { }
                }
                // Chỉ xét đúng các thư mục người dùng ghi được. Trước đây mẫu
                // "desktop|documents" khớp cả đường dẫn trong Program Files.
                if (Regex.IsMatch(low, @"\\(appdata|temp|programdata)\\"))
                    return true;
                return Regex.IsMatch(low,
                    @"\\users\\(public|[^\\]+)\\(downloads|desktop|documents)\\|\\users\\public\\");
            }
            catch { return false; }
        }

        // Thư mục chứa tệp payload hoặc DLL sideload đã biết. opera.exe có chữ ký
        // chạy cạnh adback.dat/opera_elf.dll là dấu hiệu mạnh của bản Docusment.
        public static bool HasPayloadSibling(string dir)
        {
            try
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
                RulesData rules = Rules.Current;
                // Chỉ tên payload đã biết. Không dùng danh sách DLL sideload chung:
                // System32 có sẵn version.dll/winmm.dll nên sẽ báo nhầm mọi exe hệ thống.
                foreach (string f in Directory.GetFiles(dir))
                {
                    if (rules.IsPayloadName(Path.GetFileName(f))) return true;
                }
            }
            catch { }
            return false;
        }

        // Lenh khoi dong tro vao tep chay co vi tri / ten dang ngo, du khong co script.
        public static string ExeLocationReason(string cmd)
        {
            try
            {
                string exe = ExePathOf(cmd);
                if (exe.Length < 4) return null;
                // Tác vụ/mục khởi động của chính ShieldGate không phải virus.
                if (Paths.IsOwnPath(exe)) return null;
                string ext = Path.GetExtension(exe).ToLowerInvariant();
                bool isExe = ext == ".exe" || ext == ".scr" || ext == ".com" || ext == ".pif";
                // PersistExts có cả .exe; nhánh script chỉ dành cho đuôi không phải PE.
                bool isScript = Rules.Current.PersistExts.Contains(ext) && !isExe;
                if (!isExe && !isScript) return null;
                string leaf = Path.GetFileName(exe);
                bool numeric = Regex.IsMatch(leaf, @"^\d{1,3}\.(exe|scr|com|pif)$");
                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                bool inWin = win.Length > 0 && exe.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase);
                if (SystemNames.Contains(leaf) && !inWin) return "fake-system-name";

                string low = exe.ToLowerInvariant();
                if (low.Contains("\\$recycle.bin\\") || low.Contains("\\recycler\\")) return "run-from-recycler";

                bool removable = false;
                if (exe.Length > 2 && exe[1] == ':')
                {
                    try
                    {
                        removable = new DriveInfo(exe.Substring(0, 1)).DriveType == DriveType.Removable;
                    }
                    catch { }
                }

                // Script (.bat/.cmd/.vbs...) trong vùng người dùng ghi được: dropper
                // của biến thể Docusment là 1.bat trong %TEMP% hoặc trên USB.
                if (isScript)
                    return (removable || IsUserWritablePath(exe)) ? "script-in-drop-folder" : null;

                if (removable) return "run-from-removable";

                string dir = (Path.GetDirectoryName(exe) ?? "").TrimEnd('\\');
                if (!File.Exists(exe))
                {
                    // Mục khởi động trỏ vào tệp đã bị cách ly. Chỉ báo khi đường
                    // dẫn còn mang dấu hiệu payload/script, tránh báo nhầm ứng
                    // dụng đã gỡ (Update.exe trong AppData chẳng hạn).
                    if (PayloadNames.Contains(leaf) || numeric
                        || (isScript && IsUserWritablePath(exe)))
                        return "missing-payload-path";
                    return null;
                }
                if (numeric) return "odd-exe-name";
                // Tệp chạy hợp lệ có chữ ký vẫn đáng ngờ nếu nằm cạnh payload:
                // opera.exe + opera_elf.dll/adback.dat là mẫu sideloading.
                if (HasPayloadSibling(dir)) return "payload-sibling";
                // Chỉ "không ký + nằm trong AppData" là chưa đủ mạnh: rất nhiều
                // ứng dụng hợp lệ (Teams, updater) như vậy. Trước đây mục này bị
                // xếp High và bị xoá khỏi Run. Chỉ báo khi tên số, cạnh payload,
                // hoặc quy trình đang chạy (ScanUserProcesses) mới xét tiếp.
            }
            catch { }
            return null;
        }

        // Tep chay nam trong tham so (cmd /c "...", action cua task, gia tri Run).
        // Chi bao khi duong dan dang ngo: tuong doi co ca thu muc, ten dang so,
        // trung ten/hash payload, hoac nam trong thu muc nguoi dung ghi duoc,
        // o di dong, thu muc an hay thu muc gia. Tep trong Program Files/Windows
        // va ung dung co chu ky trong AppData duoc bo qua de tranh bao nham.
        public static string EmbeddedExeReason(string value)
        {
            try
            {
                string exe = Environment.ExpandEnvironmentVariables((value ?? "").Trim().Trim('"', '\''));
                if (exe.Length < 4) return null;
                if (Paths.IsOwnPath(exe)) return null;
                string leaf = Path.GetFileName(exe);
                if (PayloadNames.Contains(leaf)) return "payload-file";
                if (Regex.IsMatch(leaf, @"^\d{1,3}\.(exe|scr|com|pif)$")) return "odd-exe-name";
                string ext = Path.GetExtension(exe).ToLowerInvariant();
                bool isScript = Rules.Current.PersistExts.Contains(ext)
                                && ext != ".exe" && ext != ".scr" && ext != ".com" && ext != ".pif";

                if (!Path.IsPathRooted(exe))
                {
                    if (exe.IndexOf('\\') < 0 && exe.IndexOf('/') < 0) return null;
                    return "relative-exe-arg";
                }

                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (win.Length > 0 && exe.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase))
                    return null;
                if (!File.Exists(exe))
                {
                    // Muc khoi dong/task tro vao dropper da bi cach ly (1.bat/1.exe
                    // trong %TEMP% hoac tren USB). Day la nguon lay tai sinh.
                    if (IsUserWritablePath(exe) && (isScript || PayloadNames.Contains(leaf)))
                        return "missing-payload-path";
                    return null;
                }

                if (isScript)
                    return IsUserWritablePath(exe) ? "script-in-drop-folder" : null;

                if (IsPayloadFile(exe)) return "payload-file";
                if (exe.Length > 2 && exe[1] == ':')
                {
                    try
                    {
                        if (new DriveInfo(exe.Substring(0, 1)).DriveType == DriveType.Removable)
                            return "run-from-removable";
                    }
                    catch { }
                }

                string dir = Path.GetDirectoryName(exe);
                if (string.IsNullOrEmpty(dir)) return null;
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.Hidden) != 0)
                        return "exe-in-hidden-folder";
                }
                catch { }
                FolderCheck fc = CheckFolder(dir, Path.GetFileName(dir));
                if (fc != null && fc.Strong) return "exe-in-fake-folder";

                foreach (string d in DropDirs())
                    if (string.Equals(d.TrimEnd('\\'), dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                        return IsSigned(exe) ? null : "unsigned-exe-in-drop-folder";
            }
            catch { }
            return null;
        }

        private static Encoding Cp1252()
        {
            try { return Encoding.GetEncoding(1252); }
            catch { return Encoding.ASCII; }
        }

        private static string ReadCounted(byte[] d, ref int pos, bool uni)
        {
            if (pos + 2 > d.Length) return "";
            int n = BitConverter.ToUInt16(d, pos);
            pos += 2;
            int bytes = uni ? n * 2 : n;
            if (pos + bytes > d.Length) bytes = Math.Max(0, d.Length - pos);
            string s = (uni ? Encoding.Unicode : Cp1252()).GetString(d, pos, bytes);
            pos += bytes;
            return s;
        }

        private static string ReadCStr(byte[] d, int off, bool uni)
        {
            if (off <= 0 || off >= d.Length) return "";
            if (uni)
            {
                int end = off;
                while (end + 1 < d.Length && !(d[end] == 0 && d[end + 1] == 0)) end += 2;
                return Encoding.Unicode.GetString(d, off, end - off);
            }
            int z = Array.IndexOf(d, (byte)0, off);
            if (z < 0) z = d.Length;
            return Cp1252().GetString(d, off, z - off);
        }

        public static LnkInfo ReadLnk(string path)
        {
            byte[] d;
            try
            {
                FileInfo fi = new FileInfo(path);
                if (fi.Length > 1024 * 1024) return null;
                d = File.ReadAllBytes(path);
            }
            catch { return null; }
            if (d.Length < 0x4C) return null;
            if (BitConverter.ToUInt32(d, 0) != 0x4C) return null;
            try
            {
                uint flags = BitConverter.ToUInt32(d, 0x14);
                int pos = 0x4C;
                if ((flags & 0x01) != 0)
                    pos += 2 + BitConverter.ToUInt16(d, pos);

                string target = "";
                if ((flags & 0x02) != 0 && pos + 0x1C <= d.Length)
                {
                    int li = pos;
                    uint liSize = BitConverter.ToUInt32(d, li);
                    uint hdr = BitConverter.ToUInt32(d, li + 4);
                    uint liFlags = BitConverter.ToUInt32(d, li + 8);
                    string basePath = "", suffix = "";
                    if ((liFlags & 0x01) != 0)
                    {
                        uint off = BitConverter.ToUInt32(d, li + 16);
                        uint uoff = hdr >= 0x24 ? BitConverter.ToUInt32(d, li + 28) : 0;
                        if (uoff != 0) basePath = ReadCStr(d, li + (int)uoff, true);
                        if (basePath.Length == 0 && off != 0)
                            basePath = ReadCStr(d, li + (int)off, false);
                    }
                    uint cps = BitConverter.ToUInt32(d, li + 24);
                    uint ucps = hdr >= 0x24 ? BitConverter.ToUInt32(d, li + 32) : 0;
                    if (ucps != 0) suffix = ReadCStr(d, li + (int)ucps, true);
                    if (suffix.Length == 0 && cps != 0)
                        suffix = ReadCStr(d, li + (int)cps, false);
                    target = basePath + suffix;
                    if (liSize == 0) return null;
                    pos = li + (int)liSize;
                }

                bool uni = (flags & 0x80) != 0;
                LnkInfo info = new LnkInfo();
                if ((flags & 0x04) != 0) ReadCounted(d, ref pos, uni);
                if ((flags & 0x08) != 0) ReadCounted(d, ref pos, uni);
                if ((flags & 0x10) != 0) info.WorkDir = ReadCounted(d, ref pos, uni);
                if ((flags & 0x20) != 0) info.Args = ReadCounted(d, ref pos, uni);
                if ((flags & 0x40) != 0) info.Icon = ReadCounted(d, ref pos, uni);
                info.Target = target;
                return info;
            }
            catch { return null; }
        }

        public static bool IsUnder(string path, string root)
        {
            string r = (root ?? "").TrimEnd('\\');
            if (r.Length == 0 || string.IsNullOrEmpty(path)) return false;
            if (string.Equals(path.TrimEnd('\\'), r, StringComparison.OrdinalIgnoreCase)) return true;
            return path.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private static string Shorten(string s)
        {
            return s.Length > 120 ? s.Substring(0, 120) : s;
        }

        public static bool LnkVerdict(string path, string root, FileAttributes attrs,
                                      out List<string> reasons)
        {
            reasons = new List<string>();
            string baseName = Path.GetFileNameWithoutExtension(path);
            LnkInfo info = ReadLnk(path);
            if (info != null)
            {
                string target = (info.Target ?? "").Trim();
                string leaf = target.Length > 0 ? Path.GetFileName(target).ToLowerInvariant() : "";
                if (leaf.Length > 0 && DangerExes.Contains(leaf))
                    reasons.Add("target=" + leaf);
                string args = info.Args ?? "";
                if (args.Length > 0 && ArgsRe.IsMatch(args))
                    reasons.Add("args=" + (args.Length > 120 ? args.Substring(0, 120) : args));

                // Lenh chay mot tep .exe/.bat/.vbs bang duong dan tuong doi tren chinh o.
                // Mau "Docusment" dung: /q /c "Docusment\1\1.exe 442 101".
                Match pm = Regex.Match(args,
                    @"(?i)([^\s""']+\.(exe|scr|com|pif|bat|cmd|vbs|vbe|js|jse|wsf|hta))");
                if (pm.Success)
                {
                    string payload = pm.Groups[1].Value.Trim('"');
                    // Chi coi la dang ngo khi duong dan tuong doi co ca thu muc
                    // ("Docusment\1\1.exe"). Tham so kieu "--processStart Discord.exe"
                    // la cach viet binh thuong cua shortcut hop le.
                    bool inFolder = payload.IndexOf('\\') >= 0 || payload.IndexOf('/') >= 0;
                    if (!Path.IsPathRooted(payload) && inFolder)
                        reasons.Add("args-relative-exe=" + Shorten(payload));
                    else if (IsUnder(payload, root))
                        reasons.Add("args-drive-exe=" + Shorten(payload));
                }

                // B3: tham so dai > 260 ky tu hoac dem ca tram khoang trang /
                // ky tu vo hinh de che lenh that. Khong du mot minh de ket luan.
                if (PaddedArgs(args)) reasons.Add("padded-args");

                if (Regex.IsMatch(leaf, @"^\d{1,3}\.(exe|scr|com|pif)$"))
                    reasons.Add("target-odd-name");

                // Shortcut dat ten giong nhan o dia: dau hieu kinh dien cua virus USB.
                try
                {
                    string limbName = Path.GetFileNameWithoutExtension(path);
                    string pathRoot = Path.GetPathRoot(root);
                    if (pathRoot != null && root.TrimEnd('\\').Length <= pathRoot.TrimEnd('\\').Length
                        && pathRoot.Length >= 2)
                    {
                        string label = new DriveInfo(pathRoot.Substring(0, 1)).VolumeLabel;
                        if (!string.IsNullOrEmpty(label)
                            && string.Equals(limbName, label, StringComparison.OrdinalIgnoreCase))
                            reasons.Add("named-after-drive");
                    }
                }
                catch { }

                // A2: ten shortcut theo mau o dia: "Removable Disk (F:)",
                // "Copy of 2", "<nhan> (16 GB)". Mau nam trong rules.json.
                foreach (string[] p in Rules.Current.DriveNamePatterns)
                    if (Regex.IsMatch(baseName, p[0], RegexOptions.IgnoreCase))
                    {
                        reasons.Add(p[1]);
                        break;
                    }

                if (target.Length > 0 && IsUnder(target, root))
                {
                    reasons.Add("target-on-drive");
                    try
                    {
                        string dir = Path.GetDirectoryName(target);
                        if (!string.IsNullOrEmpty(dir))
                        {
                            if ((File.GetAttributes(dir) & FileAttributes.Hidden) != 0)
                                reasons.Add("target-in-hidden-folder");
                            else
                            {
                                Detect.FolderCheck fc = Detect.CheckFolder(dir, Path.GetFileName(dir));
                                if (fc != null && fc.Strong) reasons.Add("target-in-fake-folder");
                            }
                        }
                    }
                    catch { }
                }

                if (target.Length > 0 && IsUnder(target, root))
                {
                    string expanded = Environment.ExpandEnvironmentVariables(target);
                    if (!File.Exists(expanded) && !Directory.Exists(expanded))
                        reasons.Add("target-missing");
                }

                // A1: tai lieu bi an cung ten, shortcut tro di noi khac. Virus
                // shortcut giau tai lieu that roi dat .lnk cung ten de moi bam.
                HiddenDocumentShadow(path, baseName, target, reasons);
            }
            else if ((attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0)
            {
                reasons.Add("unreadable-hidden");
            }

            string sibling = Path.Combine(Path.GetDirectoryName(path), baseName);
            if (Directory.Exists(sibling))
            {
                try
                {
                    if ((File.GetAttributes(sibling) & FileAttributes.Hidden) != 0)
                        reasons.Add("shadows-hidden-folder");
                }
                catch { }
            }

            int score = 0;
            foreach (string r in reasons)
            {
                if (r.StartsWith("target=") || r.StartsWith("args=") || r == "shadows-hidden-folder"
                    || r.StartsWith("shadows-hidden-document=")
                    || r.StartsWith("args-relative-exe=") || r.StartsWith("args-drive-exe=")
                    || r == "drive-shortcut-name"
                    || r == "target-in-hidden-folder" || r == "target-in-fake-folder")
                    score += 3;
                else score += 2;
            }
            return score >= 3;
        }

        // Tai lieu (.doc, .pdf...) bi an cung ten voi shortcut, trong khi shortcut
        // khong tro ve chinh tai lieu do. Bo qua truong hop shortcut tro dung tai
        // lieu (nguoi dung tu tao shortcut cho tai lieu cua minh).
        private static void HiddenDocumentShadow(string lnkPath, string baseName, string target,
                                                 List<string> reasons)
        {
            if (string.IsNullOrEmpty(baseName)) return;
            try
            {
                string dir = Path.GetDirectoryName(lnkPath);
                if (string.IsNullOrEmpty(dir)) return;
                string[] matches = Directory.GetFiles(dir, baseName + ".*");
                foreach (string m in matches)
                {
                    if (string.Equals(m, lnkPath, StringComparison.OrdinalIgnoreCase)) continue;
                    if (!Rules.Current.IsDocumentExt(Path.GetExtension(m))) continue;
                    FileAttributes a;
                    try { a = File.GetAttributes(m); }
                    catch { continue; }
                    if ((a & (FileAttributes.Hidden | FileAttributes.System)) == 0) continue;

                    bool pointsHere = false;
                    if (!string.IsNullOrEmpty(target))
                    {
                        try
                        {
                            string t = Path.GetFullPath(Environment.ExpandEnvironmentVariables(target));
                            string here = Path.GetFullPath(m);
                            pointsHere = string.Equals(t.TrimEnd('\\'), here.TrimEnd('\\'),
                                                       StringComparison.OrdinalIgnoreCase);
                        }
                        catch { }
                    }
                    if (pointsHere) continue;

                    reasons.Add("shadows-hidden-document=" + Path.GetFileName(m));
                    return;
                }
            }
            catch { }
        }

        // Tham so shortcut dai bat thuong hoac bi dem bang khoang trang / ky tu
        // vo hinh de che lenh that. Microsoft van co mau LNK ngan doc hai, nen
        // day chi la mot dau hieu (trong so thap), khong tu no ket luan.
        private static bool PaddedArgs(string args)
        {
            if (string.IsNullOrEmpty(args)) return false;
            if (args.Length > 260) return true;
            int run = 0, best = 0;
            foreach (char ch in args)
            {
                bool blank = char.IsWhiteSpace(ch) || UsbRestore.IsInvisible(ch);
                if (blank)
                {
                    run++;
                    if (run > best) best = run;
                }
                else run = 0;
                if (char.IsControl(ch) && ch != '\t' && ch != '\r' && ch != '\n') return true;
            }
            return best >= 32;
        }

        public static bool ScriptVerdict(string path, FileAttributes attrs, int depth,
                                         out List<string> reasons)
        {
            reasons = new List<string>();
            string low = Snippet(path).ToLowerInvariant();
            string ext = Path.GetExtension(path).ToLowerInvariant();
            bool hidden = (attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0;
            List<string> hits = new List<string>();
            foreach (string m in ScriptMarkers)
                if (low.Contains(m)) hits.Add(m);

            if (hits.Count >= 3)
                reasons.Add("markers=" + string.Join(",", hits.ToArray()));
            else if (hits.Count >= 2 && (hidden || depth <= 1))
                reasons.Add("markers=" + string.Join(",", hits.ToArray()));
            if (ext == ".vbe" && low.Contains("#@~^"))
                reasons.Add("encoded-vbscript");
            return reasons.Count > 0;
        }

        public static string Snippet(string path)
        {
            try
            {
                byte[] buf = new byte[8192];
                int n;
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    n = fs.Read(buf, 0, buf.Length);
                if (n <= 0) return "";
                byte[] raw = new byte[n];
                Array.Copy(buf, raw, n);
                return Cp1252().GetString(raw) + "\n" + Encoding.Unicode.GetString(raw);
            }
            catch { return ""; }
        }

        public static bool AutorunVerdict(string path, out List<string> reasons)
        {
            reasons = new List<string>();
            string text = Snippet(path);
            if (!AutorunRe.IsMatch(text)) return false;

            // D1: cau truc autorun.inf cua virus - ke ca khi khong co payload
            // duoi dang .exe: shellexecute, shell\...\command, USEAUTOPLAY=1.
            if (AutorunPayloadRe.IsMatch(text)) reasons.Add("autorun-payload");
            foreach (string[] p in Rules.Current.AutorunPatterns)
                if (Regex.IsMatch(text, p[0]) && !reasons.Contains(p[1]))
                    reasons.Add(p[1]);
            // action=Open + icon=shell32.dll,4: cap dau hieu Gamarue hay dung.
            if (Regex.IsMatch(text, @"(?im)^\s*action\s*=\s*open\s*$")
                && Regex.IsMatch(text, @"(?im)^\s*icon\s*=.*shell32\.dll\s*,\s*4\b"))
                reasons.Add("autorun-icon");
            // Bien the Docusment: AUTORUN.INF chi co icon=ATTT.ico (tep an+he thong
            // ngay canh), khong co open/shellexecute. Mot minh chua du de cach ly.
            if (reasons.Count == 0)
            {
                Match m = Regex.Match(text, @"(?im)^\s*icon\s*=\s*([^,\r\n]+)");
                if (m.Success)
                {
                    string icon = m.Groups[1].Value.Trim().Trim('"');
                    if (icon.Length > 0 && icon.IndexOf('%') < 0
                        && !Regex.IsMatch(icon, @"(?i)(shell32|imageres|explorer)\.(dll|exe)"))
                    {
                        try
                        {
                            string dir = Path.GetDirectoryName(path);
                            string full = Path.Combine(dir, icon);
                            if (File.Exists(full))
                            {
                                FileAttributes a = File.GetAttributes(full);
                                if ((a & (FileAttributes.Hidden | FileAttributes.System)) != 0)
                                    reasons.Add("autorun-icon-only");
                            }
                        }
                        catch { }
                    }
                }
            }
            return reasons.Count > 0;
        }

        public static CommandCheck CommandVerdict(string cmd)
        {
            if (string.IsNullOrWhiteSpace(cmd)) return null;
            CommandCheck c = new CommandCheck();
            string loc = ExeLocationReason(cmd);
            if (loc != null)
            {
                c.Reasons.Add(loc);
                c.High = true;
            }

            // Lenh boc tep chay khac trong tham so: cmd /c "Docusment\1\1.exe",
            // action cua task hoac gia tri Run tro vao AppData/Temp/USB.
            string primary = ExePathOf(cmd);
            List<string> candidates = new List<string>();
            List<string> quoted = new List<string>();
            foreach (Match m in Regex.Matches(cmd, "\"([^\"]+\\.(exe|scr|com|pif|bat|cmd|vbs|vbe|js|jse|wsf|hta|ps1))\""))
            {
                quoted.Add(m.Groups[1].Value);
                candidates.Add(m.Groups[1].Value);
            }
            foreach (Match m in Regex.Matches(cmd, @"(?i)([^\s""']+\.(exe|scr|com|pif|bat|cmd|vbs|vbe|js|jse|wsf|hta|ps1))"))
            {
                string part = m.Groups[1].Value;
                bool insideQuoted = false;
                foreach (string q in quoted)
                    if (q.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        insideQuoted = true;
                        break;
                    }
                if (!insideQuoted) candidates.Add(part);
            }
            foreach (string raw in candidates)
            {
                string arg = raw.Trim('"', '\'');
                if (arg.Length < 4) continue;
                // Bo qua chinh lenh va cac manh cua duong dan co dau cach
                // (vd "C:\Program Files\App\app.exe" bi cat thanh "Files\App\app.exe").
                if (primary.Length > 0
                    && (string.Equals(arg, primary, StringComparison.OrdinalIgnoreCase)
                        || primary.IndexOf(arg, StringComparison.OrdinalIgnoreCase) >= 0))
                    continue;
                string reason = EmbeddedExeReason(arg);
                if (reason != null && !c.Reasons.Contains(reason))
                    c.Reasons.Add(reason);
                if (reason != null) c.High = true;
            }

            foreach (string[] p in HighPatterns)
                if (Regex.IsMatch(cmd, p[0], RegexOptions.IgnoreCase))
                {
                    c.Reasons.Add(p[1]);
                    c.High = true;
                }
            List<string> med = new List<string>();
            foreach (string[] p in MedPatterns)
                if (Regex.IsMatch(cmd, p[0], RegexOptions.IgnoreCase)) med.Add(p[1]);
            if (!c.High && med.Count < 2) return null;
            c.Reasons.AddRange(med);
            return c;
        }
    }
}
