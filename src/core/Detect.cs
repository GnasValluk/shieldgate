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

        // Tên GUID (khoá DPAPI trong %APPDATA%\Microsoft\Protect, gói tải của
        // Windows): máy sinh nhưng là tên hợp lệ, không phải tên virus.
        private static readonly Regex GuidNameRe = new Regex(
            @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$",
            RegexOptions.Compiled);

        // Chuỗi chỉ gồm ký tự base64: tên tài liệu do công cụ sao lưu mã hoá,
        // không phải tên tệp chạy.
        private static readonly Regex Base64NameRe = new Regex(
            @"^[A-Za-z0-9+/_\-]+={0,2}$", RegexOptions.Compiled);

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
                RulesData rules = Rules.Current;
                // Không dùng FileInfo: tên chứa ">" (mẫu bZBADQW...) làm nó ném
                // ArgumentException nên tệp payload kiểu đó bị bỏ qua.
                long size = WinPath.Size(WinPath.Ext(path));
                if (size < 0 || size > 10 * 1024 * 1024) return false;
                if (rules.IsPayloadName(Leaf(path))) return true;
                foreach (long want in rules.PayloadSizes)
                    if (size == want)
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

        // Đường dẫn nằm trong thư mục tạm của Windows/hồ sơ người dùng. Shortcut
        // trỏ thẳng vào %TEMP%\1.exe (không qua cmd) là mẫu mới gặp trên máy khách
        // tháng 12/2026; tệp có thể đã bị xoá nên phải nhận diện cả khi thiếu đích.
        public static bool IsTempPath(string path)
        {
            try
            {
                string p = Environment.ExpandEnvironmentVariables((path ?? "").Trim().Trim('"', '\''));
                if (p.Length < 4) return false;
                string tmp = Path.GetTempPath().TrimEnd('\\');
                if (tmp.Length > 2 && IsUnder(p, tmp)) return true;
                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (win.Length > 0 && IsUnder(p, Path.Combine(win, "Temp"))) return true;
                // Shortcut do máy khác ghi: tên hồ sơ không trùng máy hiện tại.
                return Regex.IsMatch(p, @"(?i)\\appdata\\local\\temp\\|\\windows\\temp\\");
            }
            catch { return false; }
        }

        // Tên tệp/tiến trình trông như chuỗi ngẫu nhiên do virus đặt cho bản sao
        // của nó. Máy khách 12/2026 để lại tiến trình con "bZBADQW@D[NB^]NEK>A^"
        // cạnh spoolsv.exe trong %APPDATA%; tên này không bị bộ lọc tên số hay
        // tên hệ thống bắt được.
        // Máy chú 12/2026 bị báo nhầm 1.613 mục vì hàm này coi mọi ký tự ngoài
        // ASCII và mọi dấu {} ~ = là "ký tự lạ": tên tài liệu tiếng Việt có dấu
        // ("NGHỊ QUYẾT THÁNG 7.2026.doc"), tệp tạm của Word (~WRS{GUID}.tmp),
        // cache của Windows ({GUID}.2.ver0x....db), khoá DPAPI dạng GUID và tên
        // base64 của công cụ sao lưu tài liệu đều bị coi là tên ngẫu nhiên.
        public static bool IsRandomName(string name)
        {
            try
            {
                // Không dùng Path.GetFileName*: tên mẫu có ký tự ">" và "?" nên
                // các hàm đó ném ArgumentException trên .NET Framework 4.0.
                string leaf = (name ?? "").Trim();
                int slash = leaf.LastIndexOfAny(new char[] { '\\', '/' });
                if (slash >= 0) leaf = leaf.Substring(slash + 1);
                int dot = leaf.LastIndexOf('.');
                if (dot > 0) leaf = leaf.Substring(0, dot).Trim();
                if (leaf.Length < 8 || leaf.Length > 80) return false;
                // Tệp tạm/khoá của Office ("~WRS{...}.tmp", "~$Báo cáo.doc",
                // ".~lock.…doc#") luôn bắt đầu bằng "~" hoặc "."; người dùng
                // không đặt tên như vậy cho tệp chạy được.
                if (leaf[0] == '~' || leaf[0] == '.') return false;
                if (GuidNameRe.IsMatch(leaf)) return false;
                int letters = 0, upper = 0, digits = 0, vowels = 0, symbols = 0, foreign = 0;
                foreach (char c in leaf)
                {
                    // Chữ có dấu (tiếng Việt), emoji: tên do người đặt, không
                    // phải tên máy sinh. Đếm riêng rồi bỏ qua cả tên.
                    if (c > 127) { foreign++; continue; }
                    if (c >= 'a' && c <= 'z')
                    {
                        letters++;
                        if (c == 'a' || c == 'e' || c == 'i' || c == 'o' || c == 'u' || c == 'y')
                            vowels++;
                    }
                    else if (c >= 'A' && c <= 'Z')
                    {
                        letters++;
                        upper++;
                        if (c == 'A' || c == 'E' || c == 'I' || c == 'O' || c == 'U' || c == 'Y')
                            vowels++;
                    }
                    else if (c >= '0' && c <= '9') digits++;
                    else if (c == ' ' || c == '-' || c == '_' || c == '.' || c == '('
                             || c == ')' || c == '\'' || c == ',' || c == '{' || c == '}'
                             || c == '~' || c == '=' || c == '+' || c == '/' || c == '&'
                             || c == '!' || c == '#') { }
                    else symbols++;
                }
                if (foreign > 0) return false;
                // Tài liệu được công cụ sao lưu đặt tên base64 (máy chú 12/2026:
                // 1.116 tệp trong C:\Users\Public\Publics\<3>\<hex>\): chuỗi dài,
                // chỉ gồm ký tự base64. Tên tệp chạy thật không dài như vậy.
                if (leaf.Length >= 24 && Base64NameRe.IsMatch(leaf)) return false;
                // Từ hai ký tự lạ trở lên (@ [ ] ^ > | ...) là quá bất thường với
                // tên chương trình. Một ký tự (& trong "AT&T") thì bình thường.
                if (symbols >= 2) return true;
                if (letters < 10) return false;
                // Không có (hoặc gần như không có) nguyên âm + chữ hoa/số rải rác:
                // "qwrtpsdfg", "aB3xK9mQ2pL". Từ tiếng Anh/Việt thật không như vậy.
                bool noVowels = vowels * 100 <= letters * 12;
                return noVowels && (upper >= 2 || digits >= 1 || letters >= 14);
            }
            catch { return false; }
        }

        // Tên tệp cuối, chịu được ký tự NTFS mà .NET coi là không hợp lệ
        // (">", "|"): Path.GetFileName ném ArgumentException đúng với loại tên
        // mẫu virus dùng (bZBADQW@D[NB^]NEK>A^), khiến cả tệp lẫn tiến trình bị
        // bỏ qua trong im lặng. Mọi chỗ đọc đường dẫn từ đĩa/WMI phải dùng hàm này.
        public static string Leaf(string path)
        {
            string p = (path ?? "").Trim().Trim('"');
            int i = p.LastIndexOfAny(new char[] { '\\', '/' });
            return i >= 0 ? p.Substring(i + 1) : p;
        }

        // Thư mục cha, cùng lý do trên (Path.GetDirectoryName cũng ném lỗi).
        public static string DirName(string path)
        {
            string p = (path ?? "").Trim().Trim('"');
            int i = p.LastIndexOfAny(new char[] { '\\', '/' });
            if (i < 0) return "";
            if (i == 2 && p.Length > 2 && p[1] == ':') return p.Substring(0, 3);
            return p.Substring(0, i);
        }

        // Đuôi tệp (kể cả dấu chấm, chữ thường); rỗng khi không có.
        public static string Ext(string path)
        {
            string leaf = Leaf(path);
            int dot = leaf.LastIndexOf('.');
            if (dot <= 0 || dot == leaf.Length - 1) return "";
            return leaf.Substring(dot).ToLowerInvariant();
        }

        // Tệp chạy được hoặc script (rules.persistExts). Tên ngẫu nhiên chỉ đáng
        // ngờ với loại tệp này: bản sao tài liệu, cache Windows, lối tắt trong
        // Recent không phải payload dù tên do máy đặt.
        public static bool IsRunnableFile(string name)
        {
            return Rules.Current.PersistExts.Contains(Ext(name));
        }

        // So sánh đường dẫn khi một trong hai có thể chứa ký tự .NET từ chối.
        public static bool SamePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            try
            {
                return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
                                     StringComparison.OrdinalIgnoreCase);
            }
            catch { }
            return string.Equals(NormPath(a), NormPath(b), StringComparison.OrdinalIgnoreCase);
        }

        private static string NormPath(string p)
        {
            return (p ?? "").Trim().Trim('"').Replace('/', '\\').TrimEnd('\\');
        }

        // Đường dẫn tuyệt đối, không dùng Path.IsPathRooted (ném lỗi với ">").
        public static bool IsRooted(string path)
        {
            string p = (path ?? "").Trim().Trim('"');
            if (p.Length < 3) return false;
            if (p[1] == ':' && (p[2] == '\\' || p[2] == '/')) return true;
            return p[0] == '\\' || p[0] == '/';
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

        // Script (.bat/.cmd/.vbs/.ps1) do mot muc khoi dong/tac vu goi qua trinh
        // thong dich (powershell -File, cmd /c ...). "Nam trong thu muc nguoi dung
        // ghi duoc" mot minh chua du: may 12/2026 bao nham muc Run
        // "NeetReplayExport" chay ...\Temp\opencode\neet_export\supervise_export.ps1
        // (ten do nguoi dat, tep da bi don). Chi bao khi co them bang chung:
        // ten may sinh (1.bat), dat ngay trong %TEMP%, hoac noi dung co marker
        // script doc hai.
        internal static bool ScriptPayloadSuspicious(string exe)
        {
            try
            {
                string leaf = Leaf(exe);
                if (Ext(exe).Length == 0) return false;
                if (Regex.IsMatch(leaf, @"^\d{1,3}\.[a-z0-9]{1,4}$", RegexOptions.IgnoreCase))
                    return true;
                if (IsRandomName(leaf)) return true;
                if (IsInTempRoot(exe)) return true;
                string low = Snippet(exe).ToLowerInvariant();
                if (low.Length == 0) return false;
                int hits = 0;
                foreach (string m in ScriptMarkers)
                    if (low.Contains(m)) hits++;
                return hits >= 2;
            }
            catch { return false; }
        }

        // Tep nam ngay trong %TEMP% (khong qua thu muc con): dropper thuong tha
        // thang vao day, con ung dung that tao thu muc rieng cua no.
        private static bool IsInTempRoot(string path)
        {
            string dir = NormPath(DirName(path));
            if (dir.Length == 0) return false;
            string tmp = NormPath(Path.GetTempPath());
            if (tmp.Length > 2 && string.Equals(dir, tmp, StringComparison.OrdinalIgnoreCase))
                return true;
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            return win.Length > 0
                   && string.Equals(dir, NormPath(Path.Combine(win, "Temp")),
                                    StringComparison.OrdinalIgnoreCase);
        }

        // Script co ten nguoi dat, khong phai dropper, trong thu muc nguoi dung
        // ghi duoc: bang chung "temp-path"/"hidden-powershell" khong con gia tri
        // khi chinh tep do da duoc xet la vo hai.
        private static bool IsBenignScript(string path)
        {
            string exe = Environment.ExpandEnvironmentVariables((path ?? "").Trim().Trim('"', '\''));
            if (exe.Length < 4 || !IsRooted(exe)) return false;
            string ext = Ext(exe);
            if (ext.Length == 0 || !Rules.Current.PersistExts.Contains(ext)) return false;
            if (ext == ".exe" || ext == ".scr" || ext == ".com" || ext == ".pif") return false;
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (win.Length > 0 && exe.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase))
                return false;
            return IsUserWritablePath(exe) && !ScriptPayloadSuspicious(exe);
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
                string ext = Ext(exe);
                bool isExe = ext == ".exe" || ext == ".scr" || ext == ".com" || ext == ".pif";
                // PersistExts có cả .exe; nhánh script chỉ dành cho đuôi không phải PE.
                bool isScript = Rules.Current.PersistExts.Contains(ext) && !isExe;
                if (!isExe && !isScript) return null;
                string leaf = Leaf(exe);
                bool numeric = Regex.IsMatch(leaf, @"^\d{1,3}\.(exe|scr|com|pif)$",
                                             RegexOptions.IgnoreCase);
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
                {
                    if (removable) return "script-in-drop-folder";
                    if (!IsUserWritablePath(exe)) return null;
                    return ScriptPayloadSuspicious(exe) ? "script-in-drop-folder" : null;
                }

                if (removable) return "run-from-removable";

                string dir = DirName(exe).TrimEnd('\\');
                if (!File.Exists(exe))
                {
                    // Mục khởi động trỏ vào tệp đã bị cách ly. Chỉ báo khi đường
                    // dẫn còn mang dấu hiệu payload/script, tránh báo nhầm ứng
                    // dụng đã gỡ (Update.exe trong AppData chẳng hạn).
                    if (PayloadNames.Contains(leaf) || numeric
                        || (IsUserWritablePath(exe) && (isScript || IsRandomName(leaf))))
                        return "missing-payload-path";
                    return null;
                }
                // Tên ngẫu nhiên chưa ký trong vùng người dùng ghi được: mục khởi
                // động sẽ bật lại bản sao vừa bị cách ly và Windows báo "System
                // Error. Code: 2" mỗi lần đăng nhập.
                if (!numeric && IsRandomName(leaf) && !IsSigned(exe)
                    && IsUserWritablePath(exe))
                    return "random-exe-name";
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
                string leaf = Leaf(exe);
                if (PayloadNames.Contains(leaf)) return "payload-file";
                if (Regex.IsMatch(leaf, @"^\d{1,3}\.(exe|scr|com|pif)$",
                                  RegexOptions.IgnoreCase)) return "odd-exe-name";
                string ext = Ext(exe);
                bool isScript = Rules.Current.PersistExts.Contains(ext)
                                && ext != ".exe" && ext != ".scr" && ext != ".com" && ext != ".pif";

                if (!IsRooted(exe))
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
                    // Script ten binh thuong (muc khoi dong cu cua mot cong cu
                    // that, tep da bi don) khong tinh.
                    if (IsUserWritablePath(exe)
                        && (PayloadNames.Contains(leaf) || IsRandomName(leaf)
                            || (isScript && ScriptPayloadSuspicious(exe))))
                        return "missing-payload-path";
                    return null;
                }

                if (isScript)
                    return IsUserWritablePath(exe) && ScriptPayloadSuspicious(exe)
                           ? "script-in-drop-folder" : null;

                if (IsPayloadFile(exe)) return "payload-file";
                if (IsRandomName(leaf) && !IsSigned(exe) && IsUserWritablePath(exe))
                    return "random-exe-name";
                if (exe.Length > 2 && exe[1] == ':')
                {
                    try
                    {
                        if (new DriveInfo(exe.Substring(0, 1)).DriveType == DriveType.Removable)
                            return "run-from-removable";
                    }
                    catch { }
                }

                string dir = DirName(exe);
                if (string.IsNullOrEmpty(dir)) return null;
                try
                {
                    if ((File.GetAttributes(dir) & FileAttributes.Hidden) != 0)
                        return "exe-in-hidden-folder";
                }
                catch { }
                FolderCheck fc = CheckFolder(dir, Leaf(dir));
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
                // Virus tao shortcut toi tep da bi xoa: Windows/WScript khong ghi
                // LinkInfo, duong dan chi con trong LinkTargetIDList hoac
                // EnvironmentVariableDataBlock. Doc them de khong bo sot.
                if (target.Length == 0) target = TargetFromExtraData(d, pos);
                if (target.Length == 0) target = TargetFromIdList(d);
                info.Target = target;
                return info;
            }
            catch { return null; }
        }

        // LinkTargetIDList: danh sach shell item, moi item co kich thuoc rieng.
        // Voi duong dan tep thi item volume (0x2F) chua "C:\" va cac item
        // thu muc/tep (0x31/0x32/0x30) chua ten. Ten Unicode dai nam trong
        // khoi mo rong cua item, khong phai luc nao cung sat cuoi item.
        private static string TargetFromIdList(byte[] d)
        {
            try
            {
                uint flags = BitConverter.ToUInt32(d, 0x14);
                if ((flags & 0x01) == 0) return "";
                int start = 0x4C;
                if (start + 2 > d.Length) return "";
                int listSize = BitConverter.ToUInt16(d, start);
                int end = start + 2 + listSize;
                if (end > d.Length || end <= start + 2) return "";
                StringBuilder path = new StringBuilder();
                int p = start + 2;
                int guard = 0;
                while (p + 3 <= end && guard++ < 128)
                {
                    int size = BitConverter.ToUInt16(d, p);
                    if (size < 4) break;
                    int next = p + size;
                    if (next > end) break;
                    byte type = d[p + 2];
                    if (type == 0x2F)
                    {
                        // Item volume: chuoi ANSI "C:\" ngay sau type.
                        string vol = AnsiRaw(d, p + 3, next);
                        if (vol.Length >= 2 && vol[1] == ':')
                        {
                            path.Length = 0;
                            path.Append(vol);
                        }
                    }
                    else if (type == 0x30 || type == 0x31 || type == 0x32)
                    {
                        // Ten ANSI nam sau 1+4+4+2 byte metadata cua item
                        // (unknown, kich thuoc, thoi gian, thuoc tinh).
                        string name = AnsiZ(d, p + 14, next);
                        // Ten co dau tieng Viet bi CP1252 doi thanh '?', khi do
                        // dung ten Unicode dai trong khoi mo rong thay the.
                        if (name.Length == 0 || name.IndexOf('?') >= 0)
                        {
                            string uni = ItemName(d, p + 3, next);
                            if (uni.Length > 0) name = uni;
                        }
                        if (name.Length > 0)
                        {
                            if (path.Length > 0 && path[path.Length - 1] != '\\') path.Append('\\');
                            path.Append(name);
                        }
                    }
                    p = next;
                }
                string result = path.ToString();
                return result.Length > 2 && result[1] == ':' ? result : "";
            }
            catch { return ""; }
        }

        private static string AnsiRaw(byte[] d, int start, int end)
        {
            if (start < 0 || start >= end || end > d.Length) return "";
            int z = start;
            while (z < end && d[z] != 0) z++;
            if (z <= start) return "";
            return Cp1252().GetString(d, start, z - start).Trim();
        }

        private static string AnsiZ(byte[] d, int start, int end)
        {
            if (start < 0 || start >= end || end > d.Length) return "";
            int z = start;
            while (z < end && d[z] != 0) z++;
            if (z <= start) return "";
            string s = Cp1252().GetString(d, start, z - start).Trim();
            if (s.IndexOf('\\') >= 0 || s.IndexOf('/') >= 0 || s.IndexOf(':') >= 0) return "";
            return s;
        }

        // Ten Unicode cua item: chon chuoi UTF-16 hop le dai nhat, co ket thuc
        // NUL. Byte cua khoi mo rong khong duoc tinh vi bi loai theo ky tu.
        private static string ItemName(byte[] d, int start, int end)
        {
            string best = "";
            for (int i = start; i + 1 < end; i++)
            {
                int q = i;
                StringBuilder sb = new StringBuilder();
                while (q + 1 < end)
                {
                    char c = (char)(d[q] | (d[q + 1] << 8));
                    if (!IsNameChar(c)) break;
                    sb.Append(c);
                    q += 2;
                }
                if (sb.Length > best.Length && q + 1 < end && d[q] == 0 && d[q + 1] == 0)
                {
                    best = sb.ToString();
                    i = q;
                }
            }
            if (best.Length == 0 || best.Length > 255) return "";
            if (best.IndexOf('\\') >= 0 || best.IndexOf('/') >= 0 || best.IndexOf(':') >= 0) return "";
            return best.Trim();
        }

        private static bool IsNameChar(char c)
        {
            if (c < 0x20 || c == 0x7F || char.IsControl(c) || char.IsSurrogate(c)) return false;
            // Byte cua khoi mo rong tao ra chu CJK/private-use gia; ten tep
            // thuc te (Latin, Viet, ...) nam duoi 0x3000.
            if (c > 0x2FFF) return false;
            if (c >= 0xE000 && c <= 0xF8FF) return false;
            return true;
        }

        // EnvironmentVariableDataBlock (0xA0000001): 260 byte ANSI + 520 byte
        // UTF-16, dung khi shortcut tro vao %TEMP%/%USERPROFILE%.
        private static string TargetFromExtraData(byte[] d, int pos)
        {
            try
            {
                int p = pos;
                int guard = 0;
                while (p + 8 <= d.Length && guard++ < 64)
                {
                    uint size = BitConverter.ToUInt32(d, p);
                    uint sig = BitConverter.ToUInt32(d, p + 4);
                    if (size < 8 || p + (long)size > d.Length) break;
                    if (sig == 0xA0000001 && size >= 8 + 780)
                    {
                        string u = Encoding.Unicode.GetString(d, p + 8 + 260, 520);
                        int z = u.IndexOf('\0');
                        if (z >= 0) u = u.Substring(0, z);
                        u = Environment.ExpandEnvironmentVariables(u.Trim());
                        if (u.Length > 2 && u[1] == ':') return u;
                    }
                    p += (int)size;
                }
            }
            catch { }
            return "";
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

                // Shortcut trên ổ/thư mục trỏ ra %TEMP% (kể cả hồ sơ người dùng
                // khác). Đích có thể đã bị cách ly: lỗi "Windows cannot find ...
                // \Temp\1.exe" khi bấm shortcut chính là dấu hiệu này.
                if (target.Length > 0 && !IsUnder(target, root))
                {
                    string te = Path.GetExtension(target).ToLowerInvariant();
                    if ((te == ".exe" || te == ".scr" || te == ".com" || te == ".pif")
                        && IsTempPath(target))
                        reasons.Add("target-temp-exe");
                }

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

            // Trọng số và ngưỡng lấy từ rules.json (AGENTS điều 7). Trước đây
            // chỗ này cộng cứng 3/2 nên target-odd-name (2 điểm) không bao giờ
            // đủ ngưỡng 3 dù rules.json đã có trọng số riêng.
            RulesData rules = Rules.Current;
            return Scoring.Evaluate(reasons, rules) >= rules.ScoreThreshold;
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
            List<string> benignScripts = new List<string>();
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
                else if (IsBenignScript(arg)) benignScripts.Add(arg);
            }

            foreach (string[] p in HighPatterns)
                if (Regex.IsMatch(cmd, p[0], RegexOptions.IgnoreCase) && !c.Reasons.Contains(p[1]))
                {
                    c.Reasons.Add(p[1]);
                    c.High = true;
                }
            // Duong dan script da xet la vo hai khong con duoc tinh la "temp-path";
            // neu khong, mot muc Run chay .ps1 ten nguoi dat trong %TEMP% van du
            // hai dau hieu trung binh (an cua so + duong dan temp) de bi bao.
            string medCmd = cmd;
            foreach (string b in benignScripts)
            {
                int at = medCmd.IndexOf(b, StringComparison.OrdinalIgnoreCase);
                if (at >= 0) medCmd = medCmd.Remove(at, b.Length);
            }
            List<string> med = new List<string>();
            foreach (string[] p in MedPatterns)
                if (Regex.IsMatch(medCmd, p[0], RegexOptions.IgnoreCase) && !med.Contains(p[1]))
                    med.Add(p[1]);
            if (!c.High && med.Count < 2) return null;
            c.Reasons.AddRange(med);
            return c;
        }
    }
}
