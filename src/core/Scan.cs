// ShieldGate - lõi quét: tìm trước, người dùng chọn, rồi mới cách ly.
// Không tự sửa gì khi chưa được xác nhận. Mọi bước đều huỷ được.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Win32;

namespace ShieldGate
{
    internal enum UsbKind { Shortcut, Script, Autorun, RootExe, HiddenFolder, FakeFolder, Other }

    internal sealed class UsbItem
    {
        public string Path;
        public string Rel;
        public UsbKind Kind;
        public List<string> Codes = new List<string>();
        public long Size;
        // Chi dung cho HiddenFolder: ten that cua thu muc khong ten (co ky tu vo hinh).
        public string FolderName;
        // Dấu hiệu đủ mạnh để bảo vệ nền tự cách ly mà không hỏi.
        public bool High;
        // Điểm rủi ro 0..10, tính từ trọng số trong rules.json.
        public int Score;
        // Chỉ gắn cờ (macro Office, DLL nghi vấn): không tự cách ly, không chọn sẵn.
        public bool FlagOnly;

        public string ReasonText { get { return S.Reason.Text(Codes); } }
    }

    internal sealed class UsbScanResult
    {
        public string Root;
        public string Drive;
        public List<UsbItem> Items = new List<UsbItem>();
        public List<string> Warnings = new List<string>();
        public int Files;
        public double Seconds;
        public bool Cancelled;
        public bool Truncated;
        public int Shortcuts;
        public int Scripts;
        public int Autoruns;
        public int RootExes;
        public int Folders;
        public int Other;
        // O chi doc (USB co khoa ghi, dia CD, anh ISO): chi xem duoc, khong sua duoc.
        public bool ReadOnly;
        // Gốc quét là ổ (G:\) hay thư mục người dùng chọn. Chế độ thư mục bỏ qua
        // các thao tác cấp ổ như tiêm autorun.inf.
        public bool IsDriveRoot;
        // Số tệp dữ liệu người dùng được giữ lại trong thư mục giả (không cách ly).
        public int KeptFiles;
        // Số tệp có tên là Base64 của một tên tài liệu: có thể khôi phục tên gốc.
        public int Base64Names;
        // Số thư mục giả còn lại trên ổ (kể cả thư mục chỉ còn tài liệu).
        public int FakeFolders;
        // Số tệp được sao chép vào kho nhưng không xoá được bản gốc (ổ khoá ghi
        // hoặc thư mục chỉ đọc). Người dùng phải xoá tay sau khi mở khoá.
        public int ReadOnlyCopied;
    }

    // Kết quả xử lý thư mục giả: cách ly payload còn sót, đổi tên Base64,
    // chuyển cả cây sang Recovered và xoá tên thư mục giả.
    internal sealed class FakeRecoverResult
    {
        public int Folders;
        public int FilesMoved;
        public int Quarantined;
        public int Failed;
        public List<string> Destinations = new List<string>();
    }

    // Phạm vi gỡ thuộc tính ẩn. Chế độ tự động chỉ chạm mục mang dấu hiệu virus
    // (Hidden + System); nút "Hiện tệp" do người dùng bấm thì gỡ cả mục họ tự ẩn.
    internal enum UnhideScope
    {
        VirusOnly,
        AllHidden
    }

    internal static class UsbScan
    {
        // Mục chỉ gắn cờ (macro Office, DLL nghi vấn) vẫn hiện trong danh sách
        // kết quả, không chọn sẵn và không tự cách ly. Ẩn mặc định khiến người
        // dùng tưởng máy sạch dù tệp có macro vẫn nằm trên ổ.
        public const bool ShowFlaggedByDefault = true;

        private static readonly Regex ScriptCmdRe = new Regex(
            @"\.(vbs|vbe|js|jse|wsf|hta)\b", RegexOptions.IgnoreCase);

        // ------------------------------------------------------------ tiến trình

        // Ảnh tiến trình nằm trong thư mục/ổ đang dọn. So sánh đã chuẩn hoá để
        // E:\DATA không khớp E:\DATA2; dùng chung cho test và StopProcesses.
        internal static bool ProcessImageUnder(string image, string root)
        {
            return !string.IsNullOrEmpty(image) && !string.IsNullOrEmpty(root)
                && Paths.IsUnder(image, root);
        }

        // Dừng mọi tiến trình chạy từ ổ/thư mục sắp dọn, không chỉ wscript/mshta.
        // Máy bệnh 3: 1.exe chạy từ thư mục giả trên E:\ ghi lại Docusment sau
        // mỗi lần dọn; bộ lọc script cũ không thấy nó. Tiến trình trong Windows
        // và chính ShieldGate được giữ nguyên.
        public static int StopProcesses(string root)
        {
            return StopProcesses(root, false);
        }

        // Chỉ dừng tiến trình có ảnh đúng bằng tệp này (dùng cho tệp payload
        // nằm ngay trong %TEMP%/ProgramData, nơi không được dừng cả thư mục).
        public static int StopImage(string path)
        {
            return StopProcesses(path, true);
        }

        // Ổ rời hoặc lượt quét cả gốc ổ: dừng tiến trình trên cả ổ, vì dropper
        // có thể nằm ngoài thư mục đang dọn nhưng vẫn ghi vào đó.
        private static string StopRoot(UsbScanResult scan)
        {
            try
            {
                if (scan.IsDriveRoot) return System.IO.Path.GetPathRoot(scan.Root);
                if (scan.Drive.Length > 0)
                {
                    string vol = System.IO.Path.GetPathRoot(scan.Root);
                    if (new DriveInfo(vol).DriveType == DriveType.Removable) return vol;
                }
            }
            catch { }
            return scan.Root;
        }

        private static int StopProcesses(string root, bool exact)
        {
            int killed = 0;
            if (string.IsNullOrEmpty(root) || root.TrimEnd('\\').Length < 3) return 0;
            // Không bao giờ dừng hàng loạt tiến trình trên ổ hệ thống.
            string volume = root.TrimEnd('\\');
            string sysDrive = Environment.GetEnvironmentVariable("SystemDrive") ?? "C:";
            if (volume.Length == 2 && volume[1] == ':'
                && volume.Equals(sysDrive, StringComparison.OrdinalIgnoreCase)) return 0;
            int self = Process.GetCurrentProcess().Id;
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string low = root.ToLowerInvariant();
            try
            {
                ManagementScope scope = new ManagementScope(@"\\.\root\cimv2");
                scope.Connect();
                ManagementObjectSearcher s = new ManagementObjectSearcher(scope, new ObjectQuery(
                    "SELECT ProcessId, Name, ExecutablePath, CommandLine FROM Win32_Process"));
                s.Options.Timeout = TimeSpan.FromSeconds(10);
                foreach (ManagementBaseObject o in s.Get())
                {
                    ManagementObject mo = o as ManagementObject;
                    if (mo == null) continue;
                    try
                    {
                        int pid = Convert.ToInt32(mo["ProcessId"]);
                        if (pid == self) continue;
                        string path = Convert.ToString(mo["ExecutablePath"]) ?? "";
                        // Tiến trình hệ thống không bao giờ là nguồn trên ổ rời.
                        if (path.Length > 0 && win.Length > 0
                            && path.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase))
                            continue;
                        bool hit = false;
                        if (path.Length > 0)
                        {
                            if (exact)
                            {
                                // So sánh được cả đường dẫn chứa ký tự ">" mà
                                // Path.GetFullPath từ chối.
                                hit = ShieldGate.Detect.SamePath(path, root);
                            }
                            else hit = ProcessImageUnder(path, root);
                        }
                        // Script host do cmd/wscript khởi chạy với đường dẫn ổ đang dọn.
                        string cmd = Convert.ToString(mo["CommandLine"]) ?? "";
                        if (!hit && cmd.Length > 0 && cmd.ToLowerInvariant().Contains(low)
                            && ScriptCmdRe.IsMatch(cmd))
                            hit = true;
                        if (!hit) continue;
                        try
                        {
                            using (Process p = Process.GetProcessById(pid)) p.Kill();
                            killed++;
                            Log.Write(S.Log.ProcessStopped(pid, root), "WARN");
                        }
                        catch { }
                    }
                    catch { }
                    finally { try { mo.Dispose(); } catch { } }
                }
            }
            catch { }
            return killed;
        }

        // ---------------------------------------------------------------- quét

        // Gốc ổ (G: hoặc G:\) khác với một thư mục người dùng chọn trên ổ đó.
        public static bool IsDriveRoot(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string full;
            try { full = System.IO.Path.GetFullPath(path); }
            catch { return false; }
            full = full.TrimEnd('\\');
            return full.Length == 2 && full[1] == ':';
        }

        private static bool UnderAny(string rel, List<string> dirs)
        {
            foreach (string d in dirs)
            {
                if (rel.Length > d.Length
                    && rel.StartsWith(d, StringComparison.OrdinalIgnoreCase)
                    && rel[d.Length] == '\\')
                    return true;
            }
            return false;
        }

        public static UsbScanResult Detect(string root, Action<int, string> progress, Func<bool> cancelled)
        {
            return Detect(root, progress, cancelled, int.MaxValue);
        }

        // Quet nhanh chi o goc o (va cac thu muc con cap 1 de nhan dien thu muc gia).
        // Dung cho kiem tra dinh ky khi USB dang cam va cho quet goc cac o tren may.
        public static UsbScanResult DetectRoot(string root)
        {
            return Detect(root, null, null, 0);
        }

        public static UsbScanResult Detect(string root, Action<int, string> progress,
                                           Func<bool> cancelled, int maxDepth)
        {
            DateTime started = DateTime.UtcNow;
            UsbScanResult result = new UsbScanResult();
            result.Root = root;
            result.Drive = root.Length >= 2 ? root.Substring(0, 2) : root;
            result.ReadOnly = Native.IsReadOnlyVolume(root);
            result.IsDriveRoot = IsDriveRoot(root);
            int seen = 0;
            WalkStats stats = new WalkStats();
            RulesData rules = Rules.Current;
            // Ảnh chụp một lần: tệp vừa bị cách ly mà xuất hiện lại là do nguồn
            // nào đó đang ghi lại. Không đọc tệp thiết lập cho từng tệp quét.
            Dictionary<string, int> reinfected = Settings.RecentPcQuarantinePaths(10);
            ScanContext context = new ScanContext();
            context.Root = root;
            context.Rules = rules;
            context.Stats = stats;
            context.IsNtfs = Native.IsNtfsVolume(root);
            // Bộ tệp của phần mềm bảo vệ USB nội bộ (USB-AT) nằm ở gốc ổ: không
            // tính là marker virus. Kiểm tra một lần cho cả lượt quét.
            bool protectionSuite = IsProtectionSuite(root, rules);
            List<string> nameless = UsbRestore.FindNameless(root);
            List<string> fakeDirs = UsbRestore.FindFakeDirs(root);
            List<TreeItem> rootExes = new List<TreeItem>();
            List<string> dirs = new List<string>();

            foreach (TreeItem f in Tree.Walk(root, stats, rules.MaxFiles, rules.MaxSeconds, maxDepth))
            {
                if (cancelled != null && cancelled())
                {
                    result.Cancelled = true;
                    break;
                }
                if (f.IsDir)
                {
                    if (f.Depth <= 2 && dirs.Count < 400) dirs.Add(f.Path);
                    continue;
                }

                seen++;
                if (progress != null && (seen % 25 == 0)) progress(seen, f.Path);

                string low = f.Name.ToLowerInvariant();
                string ext = System.IO.Path.GetExtension(low);
                bool isLnk = ext == ".lnk";
                bool isScript = ShieldGate.Detect.ScriptExts.Contains(ext);
                bool isAutorun = low == "autorun.inf";
                bool isRootExe = f.Depth == 0 &&
                    (ext == ".exe" || ext == ".com" || ext == ".pif" || ext == ".scr") &&
                    (f.Attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0;

                // Thư mục giả: đếm tài liệu người dùng còn lại và tên Base64 có
                // thể khôi phục, để UI báo rõ thay vì chỉ ghi log.
                if (fakeDirs.Count > 0 && UnderAny(f.Rel, fakeDirs))
                {
                    if (!UsbRestore.IsPayloadFile(f.Name)) result.KeptFiles++;
                    if (!UsbRestore.IsPayloadFile(f.Name)
                        && UsbRestore.DecodeName(f.Name) != null) result.Base64Names++;
                }

                UsbItem item = null;

                if (isLnk)
                {
                    List<string> why;
                    if (ShieldGate.Detect.LnkVerdict(f.Path, root, f.Attrs, out why))
                    {
                        item = MakeItem(f, UsbKind.Shortcut);
                        item.Codes.AddRange(why);
                        item.High = Strong(why);
                    }
                }
                else if (isScript)
                {
                    List<string> why;
                    if (ShieldGate.Detect.ScriptVerdict(f.Path, f.Attrs, f.Depth, out why))
                    {
                        item = MakeItem(f, UsbKind.Script);
                        item.Codes.AddRange(why);
                        item.High = why.Contains("encoded-vbscript");
                    }
                }
                else if (isAutorun)
                {
                    List<string> why;
                    if (!protectionSuite && ShieldGate.Detect.AutorunVerdict(f.Path, out why))
                    {
                        item = MakeItem(f, UsbKind.Autorun);
                        item.Codes.AddRange(why);
                        // Chi co payload that su moi du de bao ve nen tu cach ly;
                        // cau truc shellexecute/USEAUTOPLAY chi cong diem.
                        item.High = why.Contains("autorun-payload");
                    }
                }
                else if (isRootExe)
                {
                    item = MakeItem(f, UsbKind.RootExe);
                    item.Codes.Add("hidden-root-exe");
                    item.High = true;
                }
                else if (f.Depth == 0 && (ext == ".exe" || ext == ".com" || ext == ".pif" || ext == ".scr"))
                {
                    if (rules.IsRootDecoyExe(f.Name))
                    {
                        // Ten chung chung o goc o (usb.exe, update.exe): mot dau
                        // hieu, chua du de tu cach ly.
                        item = MakeItem(f, UsbKind.RootExe);
                        item.Codes.Add("root-decoy-exe");
                    }
                    else
                    {
                        result.Warnings.Add(f.Name);
                        rootExes.Add(f);
                    }
                }

                // Detector 2.0 chỉ chạy khi các luật 1.0 chưa kết luận, để không
                // thay đổi hành vi cũ và không nhân đôi cảnh báo.
                if (item == null && !f.IsDir)
                {
                    List<Finding> found = DetectorPipeline.InspectFile(context, f);
                    if (found.Count > 0)
                    {
                        item = MakeItem(f, UsbKind.Other);
                        int sum = 0;
                        bool strong = false;
                        bool flagOnly = true;
                        foreach (Finding fd in found)
                        {
                            string code = fd.Code;
                            if (!string.IsNullOrEmpty(fd.Detail)) code += "=" + fd.Detail;
                            if (!item.Codes.Contains(code)) item.Codes.Add(code);
                            sum += fd.Score;
                            if (fd.Strong) strong = true;
                            if (!fd.FlagOnly) flagOnly = false;
                        }
                        if (sum > 10) sum = 10;
                        item.Score = sum;
                        item.FlagOnly = flagOnly;
                        // Chỉ dấu hiệu mạnh mới đủ để bảo vệ nền tự cách ly.
                        item.High = strong && !flagOnly;
                    }
                }

                if (item != null)
                {
                    if (item.Score == 0) item.Score = Scoring.Evaluate(item.Codes, rules);
                    int hits;
                    if (item.Path != null && reinfected.TryGetValue(item.Path, out hits))
                    {
                        item.Codes.Add("reinfected-payload");
                        item.High = true;
                        item.Score = Scoring.Evaluate(item.Codes, rules);
                    }
                    // AGENTS điều 7: dấu hiệu mạnh nhưng chưa đủ điểm thì chỉ cảnh báo,
                    // không cho bảo vệ nền tự cách ly. Ngưỡng lấy từ rules.json.
                    if (item.High && item.Score < rules.ScoreThreshold) item.High = false;
                    try { item.Size = new FileInfo(item.Path).Length; }
                    catch { }
                    result.Items.Add(item);
                    if (item.Kind == UsbKind.Shortcut) result.Shortcuts++;
                    else if (item.Kind == UsbKind.Script) result.Scripts++;
                    else if (item.Kind == UsbKind.Autorun) result.Autoruns++;
                    else if (item.Kind == UsbKind.Other) result.Other++;
                    else result.RootExes++;
                }
            }

            // Detector theo thư mục: DLL sideloading cần nhìn cả thư mục.
            if (!stats.Truncated && dirs.Count > 0)
            {
                HashSet<string> seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (UsbItem it in result.Items) seenPaths.Add(it.Path);
                int inspected = 0;
                foreach (string dir in dirs)
                {
                    if (cancelled != null && cancelled()) { result.Cancelled = true; break; }
                    if (++inspected > 300) break;
                    List<Finding> found = DetectorPipeline.InspectDirectory(context, dir);
                    foreach (Finding fd in found)
                    {
                        string path = fd.Path;
                        if (string.IsNullOrEmpty(path)) continue;
                        if (seenPaths.Contains(path)) continue;
                        UsbItem di = new UsbItem();
                        di.Path = path;
                        di.Rel = path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                            ? path.Substring(root.Length).TrimStart('\\') : Path.GetFileName(path);
                        di.Kind = UsbKind.Other;
                        di.Codes.Add(fd.Code + (string.IsNullOrEmpty(fd.Detail) ? "" : "=" + fd.Detail));
                        di.Score = fd.Score;
                        di.FlagOnly = fd.FlagOnly;
                        // Thư mục giả có payload (thùng rác giả) đủ mạnh để bảo vệ
                        // nền xử lý: ApplyLocked chỉ cách ly payload bên trong.
                        di.High = fd.Strong && !fd.FlagOnly && fd.Score >= rules.ScoreThreshold;
                        try { di.Size = new FileInfo(path).Length; } catch { }
                        result.Items.Add(di);
                        result.Other++;
                        seenPaths.Add(path);
                    }
                }
            }

            // Thu muc khong ten: noi virus giau du lieu that cua nguoi dung.
            // Neu chi chua du lieu (khong co tep chay) thi co the tu chuyen ra goc o.
            foreach (string nm in nameless)
            {
                UsbItem fi = new UsbItem();
                fi.Path = System.IO.Path.Combine(root, nm);
                fi.Rel = S.Usb.NamelessLabel(UsbRestore.Display(nm));
                fi.Kind = UsbKind.HiddenFolder;
                fi.FolderName = nm;
                fi.Codes.Add("nameless-folder");
                fi.High = !UsbRestore.HasRiskyContent(fi.Path);
                result.Items.Add(fi);
                result.Folders++;
            }

            // Thu muc gia (vd "Docusment") khong can thu muc khong ten di kem.
            // Noi dung virus (payload) bi cach ly; du lieu nguoi dung duoc giu lai.
            foreach (string fk in fakeDirs)
            {
                string full = System.IO.Path.Combine(root, fk);
                ShieldGate.Detect.FolderCheck fc = ShieldGate.Detect.CheckFolder(full, System.IO.Path.GetFileName(fk));
                UsbItem fd = new UsbItem();
                fd.Path = full;
                fd.Rel = fk;
                fd.Kind = UsbKind.FakeFolder;
                fd.FolderName = fk;
                fd.Codes.Add(fc != null && fc.Code.Length > 0 ? fc.Code : "fake-folder-dir");
                fd.High = fc != null && fc.Strong;
                result.Items.Add(fd);
                result.Folders++;
                result.FakeFolders++;
            }

            // Tep .exe gia thu muc ("Documents" co bieu tuong thu muc nhung la chuong trinh).
            bool infected = nameless.Count > 0;
            foreach (UsbItem x in result.Items)
                if (x.High) infected = true;
            foreach (TreeItem ex in rootExes)
            {
                string bn = System.IO.Path.GetFileNameWithoutExtension(ex.Name);
                bool sameAsDir = false, dirHidden = false;
                try
                {
                    string dp = System.IO.Path.Combine(root, bn);
                    sameAsDir = Directory.Exists(dp);
                    if (sameAsDir) dirHidden = (File.GetAttributes(dp) & FileAttributes.Hidden) != 0;
                }
                catch { }
                bool folderLike = UsbRestore.LooksLikeFolderName(bn);
                if ((sameAsDir && (dirHidden || infected)) || (infected && folderLike))
                {
                    UsbItem fx = MakeItem(ex, UsbKind.RootExe);
                    fx.Codes.Add("fake-folder-exe");
                    fx.High = true;
                    try { fx.Size = new FileInfo(fx.Path).Length; }
                    catch { }
                    result.Items.Add(fx);
                    result.RootExes++;
                    result.Warnings.Remove(ex.Name);
                }
            }

            // Tep danh dau o goc o (inf.bin, Mtext.bin, ATTT.ico): bien the Docusment
            // khong co open/shellexecute nen bo doc shortcut cu khong thay gi.
            // Bộ ba này cũng chính là tệp của phần mềm bảo vệ USB-AT do đơn vị
            // dùng; IsProtectionSuite loại trừ trường hợp đó trước khi báo.
            if (result.IsDriveRoot && !protectionSuite) AddRootMarkers(root, result, rules);

            result.Files = seen;
            result.Truncated = stats.Truncated;
            result.Seconds = Math.Round((DateTime.UtcNow - started).TotalSeconds, 1);
            if (progress != null) progress(seen, null);
            return result;
        }

        // Shortcut trỏ tới công cụ hệ thống hoặc mạo danh thư mục bị ẩn:
        // đây là hai dấu hiệu mạnh nhất của virus shortcut.
        private static bool Strong(List<string> why)
        {
            foreach (string r in why)
            {
                if (r.StartsWith("target=", StringComparison.OrdinalIgnoreCase)) return true;
                if (r.StartsWith("args=", StringComparison.OrdinalIgnoreCase)) return true;
                if (r.StartsWith("args-relative-exe=", StringComparison.OrdinalIgnoreCase)) return true;
                if (r.StartsWith("args-drive-exe=", StringComparison.OrdinalIgnoreCase)) return true;
                if (r == "shadows-hidden-folder") return true;
                if (r.StartsWith("shadows-hidden-document=", StringComparison.OrdinalIgnoreCase)) return true;
                if (r == "target-in-hidden-folder") return true;
                if (r == "target-in-fake-folder") return true;
                if (r == "target-odd-name") return true;
                if (r == "target-temp-exe") return true;
            }
            return false;
        }

        private static UsbItem MakeItem(TreeItem f, UsbKind kind)
        {
            UsbItem item = new UsbItem();
            item.Path = f.Path;
            item.Rel = f.Rel;
            item.Kind = kind;
            return item;
        }

        // Tim bo tep danh dau cua virus o goc o. Tra ve danh sach tep va dat
        // iconOnly=true khi AUTORUN.INF chi co icon tro vao mot trong so do.
        internal static List<string> RootMarkerFiles(string root, RulesData rules, out bool iconOnly)
        {
            iconOnly = false;
            List<string> markers = new List<string>();
            string iconRef = "";
            try
            {
                string autorun = System.IO.Path.Combine(root, "AUTORUN.INF");
                if (File.Exists(autorun))
                {
                    string text = ShieldGate.Detect.Snippet(autorun);
                    if (text.IndexOf("[autorun]", StringComparison.OrdinalIgnoreCase) >= 0
                        && !Regex.IsMatch(text, @"(?im)^\s*(open|shellexecute|action)\s*=")
                        && !Regex.IsMatch(text, @"(?im)^\s*useautoplay\s*=\s*1\b"))
                    {
                        Match m = Regex.Match(text, @"(?im)^\s*icon\s*=\s*([^,\r\n]+)");
                        if (m.Success)
                        {
                            iconRef = m.Groups[1].Value.Trim().Trim('"');
                            iconOnly = iconRef.Length > 0;
                        }
                    }
                }
                if (rules == null) rules = Rules.Current;
                foreach (string name in rules.RootMarkerNames)
                {
                    string p = System.IO.Path.Combine(root, name);
                    if (!File.Exists(p)) continue;
                    bool hidden;
                    try
                    {
                        hidden = (File.GetAttributes(p)
                                  & (FileAttributes.Hidden | FileAttributes.System)) != 0;
                    }
                    catch { hidden = false; }
                    if (!hidden
                        && !string.Equals(name, iconRef, StringComparison.OrdinalIgnoreCase)) continue;
                    markers.Add(p);
                }
            }
            catch { }
            return markers;
        }

        // Bộ tệp ở gốc ổ của phần mềm bảo vệ USB nội bộ (USB-AT2.6): AUTORUN.INF
        // chỉ đặt icon, kèm ATTT.ico/inf.bin/Mtext.bin. Đây không phải mã độc;
        // chỉ coi là hợp lệ khi có đủ bộ tệp trong luật và autorun không có
        // open/shellexecute/action/USEAUTOPLAY (các mục đó vẫn bị bắt riêng).
        internal static bool IsProtectionSuite(string root, RulesData rules)
        {
            try
            {
                if (string.IsNullOrEmpty(root) || rules == null) return false;
                if (rules.ProtectionFiles.Count == 0) return false;
                foreach (string name in rules.ProtectionFiles)
                {
                    string p = System.IO.Path.Combine(root, name);
                    if (!System.IO.File.Exists(p)) return false;
                }
                string autorun = System.IO.Path.Combine(root, "AUTORUN.INF");
                if (System.IO.File.Exists(autorun))
                {
                    string text = ShieldGate.Detect.Snippet(autorun);
                    if (Regex.IsMatch(text, @"(?im)^\s*(open|shellexecute|action)\s*="))
                        return false;
                    if (Regex.IsMatch(text, @"(?im)^\s*useautoplay\s*=\s*1\b"))
                        return false;
                }
                return true;
            }
            catch { return false; }
        }

        private static void AddRootMarkers(string root, UsbScanResult result, RulesData rules)
        {
            bool iconOnly;
            List<string> markers = RootMarkerFiles(root, rules, out iconOnly);
            if (markers.Count == 0) return;
            bool strong = markers.Count >= 2 || iconOnly;
            foreach (string p in markers)
            {
                UsbItem it = new UsbItem();
                it.Path = p;
                it.Rel = System.IO.Path.GetFileName(p);
                it.Kind = UsbKind.Other;
                it.Codes.Add("root-marker");
                it.High = strong;
                it.Score = Scoring.Evaluate(it.Codes, rules);
                try { it.Size = new FileInfo(p).Length; } catch { }
                result.Items.Add(it);
                result.Other++;
            }
        }

        // ------------------------------------------------------------- cách ly

        public static int Apply(UsbScanResult scan, IList<UsbItem> selected,
                                out int failed, out string batch, out int stopped, Action<int> progress)
        {
            failed = 0;
            batch = "";
            stopped = 0;
            if (selected == null || selected.Count == 0) return 0;
            // GUI va bao ve nen co the cung cach ly mot thu muc gia: mot ben di
            // chuyen tep, ben kia bao loi "khong tim thay" hang tram lan. Chi mot
            // tien trinh duoc sua o tai mot thoi diem; ben kia cho roi lam tiep.
            if (!CleanLock.Enter(60000))
            {
                Log.Write(S.Log.CleanBusy(scan.Root), "WARN");
                return 0;
            }
            // Tam mo khoa ghi sau khi da giu CleanLock: chi mot tien trinh sua o
            // tai mot thoi diem, nen khong ai bat lai khoa giua luc cach ly.
            bool paused = Policy.BeginCleanPause();
            try { return ApplyLocked(scan, selected, out failed, out batch, out stopped, progress); }
            finally
            {
                if (paused) Policy.EndCleanPause();
                CleanLock.Exit();
            }
        }

        private static int ApplyLocked(UsbScanResult scan, IList<UsbItem> selected,
                                       out int failed, out string batch, out int stopped,
                                       Action<int> progress)
        {
            failed = 0;
            batch = "";
            stopped = 0;
            // Ổ khoá ghi ở gốc (USB vaccine đặt ACL chỉ trên E:\) vẫn có thể ghi
            // trong thư mục con. Kiểm tra quyền ghi theo từng thư mục thay vì bỏ
            // toàn bộ lượt; nơi nào thật sự chỉ đọc thì sao chép mẫu, giữ bản gốc.
            bool rootWritable = Native.CanWrite(scan.Root);
            if (!rootWritable) Log.Write(S.Log.DriveNotWritable(scan.Root), "WARN");
            stopped = StopProcesses(StopRoot(scan));
            batch = Quarantine.NewBatch("usb_" + (scan.Drive.Length > 0 ? scan.Drive.Substring(0, 1) : "x"), "");
            int done = 0;
            int copied = 0;
            int kept = 0;
            Dictionary<string, bool> writable =
                new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            List<string> folders = new List<string>();
            List<string> fakes = new List<string>();
            for (int i = 0; i < selected.Count; i++)
            {
                UsbItem it = selected[i];
                if (it.Kind == UsbKind.FakeFolder)
                {
                    fakes.Add(it.FolderName);
                    if (progress != null) progress(i + 1);
                    continue;
                }
                if (it.Kind == UsbKind.HiddenFolder)
                {
                    folders.Add(it.FolderName);
                    if (progress != null) progress(i + 1);
                    continue;
                }
                // Detector theo thu muc (thung rac gia...) tra ve duong dan thu muc:
                // cach ly payload ben trong, giu tai lieu nguoi dung tai cho.
                if (it.Kind == UsbKind.Other && WinPath.IsDir(WinPath.Ext(it.Path)))
                {
                    int keptHere = 0;
                    bool copyOnly = !CanWriteCached(writable, it.Path);
                    int n = QuarantineTree(it.Path, scan.Root, batch, ref failed, ref keptHere, copyOnly);
                    done += n;
                    if (copyOnly) copied += n;
                    kept += keptHere;
                    if (progress != null) progress(i + 1);
                    continue;
                }
                // Macro/DLL chỉ gắn cờ: người dùng phải tự quyết định, không cách ly.
                if (it.FlagOnly)
                {
                    Log.Write(S.Log.FlagOnlyKept(it.Path), "INFO");
                    if (progress != null) progress(i + 1);
                    continue;
                }
                // Danh sach co the da cu: bao ve nen hoac nguoi dung vua xu ly tep nay
                // truoc khi bam nut. Bo qua, khong ghi loi "Could not find file".
                if (!WinPath.Exists(WinPath.Ext(it.Path)))
                {
                    if (progress != null) progress(i + 1);
                    continue;
                }
                string err;
                bool move = CanWriteCached(writable, System.IO.Path.GetDirectoryName(it.Path));
                bool ok = move
                    ? Quarantine.Add(it.Path, scan.Root, batch, KindName(it.Kind), out err)
                    : Quarantine.Copy(it.Path, scan.Root, batch, KindName(it.Kind), out err);
                if (ok)
                {
                    done++;
                    if (!move) copied++;
                }
                else if (err.Length > 0)
                {
                    failed++;
                    Log.Write(S.Log.QuarantineFailed(it.Path, err), "ERROR");
                }
                if (progress != null) progress(i + 1);
            }

            // Thu muc gia: chi cach ly payload (1.exe, dll, dat, shortcut...).
            // Tai lieu nguoi dung bi virus doi ten Base64 duoc giu lai tai cho,
            // khi do thu muc khong xoa duoc va van con nguyen.
            foreach (string fk in fakes)
            {
                int keptHere = 0;
                string fakeDir = System.IO.Path.Combine(scan.Root, fk);
                bool copyOnly = !CanWriteCached(writable, fakeDir);
                int n = QuarantineTree(fakeDir, scan.Root, batch, ref failed, ref keptHere, copyOnly);
                done += n;
                if (copyOnly) copied += n;
                kept += keptHere;
                if (!copyOnly && keptHere == 0) UsbRestore.RemoveWrapper(scan.Root, fk);
            }

            // Tra du lieu tu thu muc khong ten ra goc o, roi xoa thu muc rong do.
            // Ổ chỉ đọc thì không thể chuyển; báo để người dùng làm tay.
            if (folders.Count > 0 && rootWritable)
            {
                RestoreResult rr = UsbRestore.Restore(scan.Root, folders, null);
                done += rr.DirsRemoved;
                failed += rr.DirsLeft;
                if (rr.Moved > 0) done += SweepRestored(scan.Root, batch);
            }
            else if (folders.Count > 0)
            {
                failed += folders.Count;
            }

            if (copied > 0)
            {
                scan.ReadOnlyCopied = copied;
                Log.Write(S.Log.ReadOnlyCopied(copied, scan.Root), "WARN");
            }
            Log.Write(S.Log.QuarantineSummary(done, scan.Root, failed));
            if (kept > 0) Log.Write(S.Log.FakeFolderKept(kept, scan.Root), "INFO");

            // Không để lại vỏ batch rỗng: lượt quét sau chỉ còn tài liệu giữ lại
            // vẫn tạo batch, và mỗi vòng nền lại thêm một thư mục trống.
            if (batch.Length > 0 && !HasQuarantinedFile(batch))
            {
                Quarantine.RemoveBatch(batch);
                batch = "";
            }
            return done;
        }

        // Ghi nhớ quyền ghi theo thư mục: mỗi thư mục chỉ thử một lần, tránh tạo
        // hàng trăm tệp dò trong cùng một lượt.
        private static bool CanWriteCached(Dictionary<string, bool> cache, string dir)
        {
            if (string.IsNullOrEmpty(dir)) return false;
            bool value;
            if (cache.TryGetValue(dir, out value)) return value;
            value = Native.CanWrite(dir);
            cache[dir] = value;
            return value;
        }

        private static bool HasQuarantinedFile(string batch)
        {
            try
            {
                string files = System.IO.Path.Combine(batch, "files");
                return Directory.Exists(files)
                    && Directory.GetFiles(files, "*.sgq", SearchOption.AllDirectories).Length > 0;
            }
            catch { return true; }   // không đọc được: giữ lại, không xoá mù.
        }

        // Tra ve so tep payload da cach ly. kept = so tep du lieu nguoi dung giu lai.
        public static int QuarantineTree(string dir, string root, string batch,
                                         ref int failed, ref int kept)
        {
            return QuarantineTree(dir, root, batch, ref failed, ref kept, false);
        }

        // copyOnly: thư mục không ghi được (ổ khoá ghi) — sao chép payload vào kho,
        // giữ nguyên bản gốc và không xoá thư mục. Người dùng xoá tay sau khi mở khoá.
        public static int QuarantineTree(string dir, string root, string batch,
                                         ref int failed, ref int kept, bool copyOnly)
        {
            int n = 0;
            kept = 0;
            if (!CleanLock.Enter(60000))
            {
                Log.Write(S.Log.CleanBusy(root), "WARN");
                return 0;
            }
            try
            {
                List<string> dirs = new List<string>();
                foreach (TreeItem t in Tree.Walk(dir))
                {
                    if (t.IsDir) { dirs.Add(t.Path); continue; }
                    // Tai lieu / anh / tep cua nguoi dung: khong dong vao.
                    if (!UsbRestore.IsPayloadFile(t.Name)) { kept++; continue; }
                    string err;
                    bool ok = copyOnly
                        ? Quarantine.Copy(t.Path, root, batch, "fake-folder", out err)
                        : Quarantine.Add(t.Path, root, batch, "fake-folder", out err);
                    if (ok) n++;
                    else if (err.Length > 0)
                    {
                        failed++;
                        Log.Write(S.Log.QuarantineFailed(t.Path, err), "ERROR");
                    }
                }
                if (copyOnly) return n;
                dirs.Sort(delegate(string a, string b) { return b.Length.CompareTo(a.Length); });
                foreach (string d in dirs)
                {
                    try { File.SetAttributes(d, FileAttributes.Normal); Directory.Delete(d, false); }
                    catch { }
                }
                bool removed = false;
                try { File.SetAttributes(dir, FileAttributes.Normal); Directory.Delete(dir, false); removed = true; }
                catch { }
                return n > 0 ? n : (removed ? 1 : 0);
            }
            finally { CleanLock.Exit(); }
        }

        // Xử lý thư mục giả còn tài liệu: cách ly payload còn sót, đổi tên Base64,
        // rồi chuyển cả cây sang Recovered\<tên> và xoá tên giả. Chỉ chạy khi người
        // dùng bấm; bảo vệ nền vẫn chỉ cách ly payload và giữ tài liệu tại chỗ.
        public static FakeRecoverResult RecoverFakeFolders(UsbScanResult scan,
                                                           IList<UsbItem> items,
                                                           Action<int, string> progress)
        {
            FakeRecoverResult r = new FakeRecoverResult();
            if (scan == null || items == null || items.Count == 0) return r;
            if (!Native.CanWrite(scan.Root))
            {
                Log.Write(S.Log.DriveNotWritable(scan.Root), "WARN");
                r.Failed = items.Count;
                return r;
            }
            if (!CleanLock.Enter(60000))
            {
                Log.Write(S.Log.CleanBusy(scan.Root), "WARN");
                return r;
            }
            bool paused = Policy.BeginCleanPause();
            try
            {
                // Dừng tiến trình đang chạy từ ổ để không bị khoá tệp khi chuyển.
                StopProcesses(StopRoot(scan));
                string batch = Quarantine.NewBatch(
                    "usb_" + (scan.Drive.Length > 0 ? scan.Drive.Substring(0, 1) : "x"), "");
                int seen = 0;
                foreach (UsbItem it in items)
                {
                    if (it == null || it.Kind != UsbKind.FakeFolder) continue;
                    seen++;
                    string dir = System.IO.Path.Combine(scan.Root, it.FolderName);
                    int failedHere = 0, kept = 0;
                    int q = QuarantineTree(dir, scan.Root, batch, ref failedHere, ref kept);
                    r.Quarantined += q;
                    if (failedHere > 0)
                    {
                        r.Failed++;
                        Log.Write(S.Log.FakeFolderQuarantineFailed(it.FolderName), "WARN");
                        if (progress != null) progress(seen, dir);
                        continue;
                    }
                    // Không còn tài liệu: QuarantineTree đã xoá thư mục rỗng.
                    if (kept == 0)
                    {
                        if (progress != null) progress(seen, dir);
                        continue;
                    }
                    int files, moveFailed;
                    string dest, reason;
                    if (UsbRestore.RecoverFakeFolder(scan.Root, it.FolderName,
                            out files, out moveFailed, out dest, out reason))
                    {
                        r.Folders++;
                        r.FilesMoved += files;
                        if (dest.Length > 0) r.Destinations.Add(dest);
                        // Thư mục bọc ngoài (vd DATA_XXXX) chỉ bị xoá khi đã rỗng.
                        UsbRestore.RemoveWrapper(scan.Root, it.FolderName);
                    }
                    else
                    {
                        r.Failed++;
                        Log.Write(S.Log.FakeFolderRecoverFailed(it.FolderName, reason), "WARN");
                    }
                    if (progress != null) progress(seen, dir);
                }
                if (batch.Length > 0 && !HasQuarantinedFile(batch))
                {
                    Quarantine.RemoveBatch(batch);
                    batch = "";
                }
                if (seen > 0)
                    Log.Write(S.Log.FakeFolderRecoverSummary(r.Folders, r.FilesMoved,
                        r.Quarantined, r.Failed, scan.Root), r.Failed > 0 ? "WARN" : "INFO");
                return r;
            }
            finally
            {
                if (paused) Policy.EndCleanPause();
                CleanLock.Exit();
            }
        }

        // Sau khi du lieu ra ngoai, quet lai va cach ly nhung dau hieu manh (shortcut /
        // script / autorun) vua lo ra. Khong dong vao tep .exe de khong xoa nham phan mem that.
        private static int SweepRestored(string root, string batch)
        {
            int n = 0;
            UsbScanResult again = UsbScan.Detect(root, null, null);
            foreach (UsbItem it in again.Items)
            {
                if (!it.High) continue;
                if (it.Kind != UsbKind.Shortcut && it.Kind != UsbKind.Script && it.Kind != UsbKind.Autorun) continue;
                string err;
                if (Quarantine.Add(it.Path, root, batch, KindName(it.Kind), out err)) n++;
            }
            return n;
        }

        private static string KindName(UsbKind kind)
        {
            switch (kind)
            {
                case UsbKind.Shortcut: return "shortcut";
                case UsbKind.Script: return "script";
                case UsbKind.Autorun: return "autorun";
                case UsbKind.Other: return "detector";
                default: return "exe-an";
            }
        }

        // Giữ nguyên thuộc tính hệ thống: desktop.ini thật, autorun.inf (được xử lý
        // riêng), thư mục hệ thống của ổ. Đổi thuộc tính các mục này dễ làm hỏng
        // hiển thị thư mục hoặc làm Explorer hiện lại thứ người dùng cố tình ẩn.
        private static bool KeepSystemAttributes(string name)
        {
            string n = name ?? "";
            if (n.Length == 0) return true;
            if (n[0] == '$') return true;
            if (string.Equals(n, "desktop.ini", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(n, "autorun.inf", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(n, "System Volume Information", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Chế độ tự động (sau khi cách ly): chỉ mục Hidden + System, dấu hiệu
        // virus đặt attrib +h +s hàng loạt. Mục người dùng tự ẩn chỉ có Hidden nên
        // được giữ nguyên.
        public static int Unhide(string root, Func<bool> cancelled)
        {
            return Unhide(root, UnhideScope.VirusOnly, cancelled);
        }

        public static int Unhide(string root, UnhideScope scope, Func<bool> cancelled)
        {
            int count = 0;
            if (!CleanLock.Enter(60000))
            {
                Log.Write(S.Log.CleanBusy(root), "WARN");
                return 0;
            }
            bool paused = Policy.BeginCleanPause();
            try
            {
                foreach (TreeItem t in Tree.Walk(root))
                {
                    if (cancelled != null && cancelled()) break;
                    try
                    {
                        if (!File.Exists(t.Path) && !Directory.Exists(t.Path)) continue;
                        if (KeepSystemAttributes(t.Name)) continue;
                        FileAttributes a = File.GetAttributes(t.Path);
                        if ((a & FileAttributes.Hidden) == 0) continue;
                        if (scope == UnhideScope.VirusOnly
                            && (a & FileAttributes.System) == 0) continue;
                        if (Native.ClearHidden(t.Path)) count++;
                    }
                    catch { }
                }
            }
            finally
            {
                if (paused) Policy.EndCleanPause();
                CleanLock.Exit();
            }
            if (count > 0) Log.Write(S.Log.Unhidden(count, root));
            return count;
        }

        // Xem trước cho pipe: đếm đúng những mục Unhide sẽ chạm, không đổi gì.
        public static int CountHidden(string root, UnhideScope scope, Func<bool> cancelled)
        {
            int count = 0;
            foreach (TreeItem t in Tree.Walk(root))
            {
                if (cancelled != null && cancelled()) break;
                try
                {
                    if (!File.Exists(t.Path) && !Directory.Exists(t.Path)) continue;
                    if (KeepSystemAttributes(t.Name)) continue;
                    FileAttributes a = File.GetAttributes(t.Path);
                    if ((a & FileAttributes.Hidden) == 0) continue;
                    if (scope == UnhideScope.VirusOnly
                        && (a & FileAttributes.System) == 0) continue;
                    count++;
                }
                catch { }
            }
            return count;
        }

        public static string DriveLabel(string root)
        {
            try
            {
                DriveInfo d = new DriveInfo(root.Substring(0, 1));
                string label = d.VolumeLabel;
                return string.IsNullOrEmpty(label) ? d.Name : d.Name + " — " + label;
            }
            catch { return root; }
        }

        public static string DriveFileSystem(string root)
        {
            try { return new DriveInfo(root.Substring(0, 1)).DriveFormat; }
            catch { return ""; }
        }
    }

    // ------------------------------------------------------------------ máy tính

    internal enum PcKind
    {
        RunValue, WinlogonShell, WinlogonUserinit, AppInit,
        MountPoint, StartupFile, Task, Process, Service, Defender,
        DroppedFile, FakeProcess, SideloadProcess,
        DriveShortcut, DriveFakeFolder, DriveHiddenFolder, DriveExe, DriveMarker,
        WmiConsumer, LnkAssoc, RegHealth, ReinfectSource
    }

    internal sealed class PcItem
    {
        public PcKind Kind;
        public bool High;
        public string Arg1;
        public string Detail;
        // Mục không sửa được vì lý do ngoài quyền của chương trình (ổ khoá ghi,
        // cần quyền quản trị...). Vẫn hiển thị, nhưng không tính vào nút Sửa.
        public string ManualReason = "";
        public Dictionary<string, object> Data = new Dictionary<string, object>();

        public bool Fixable
        {
            get { return Kind != PcKind.Defender && ManualReason.Length == 0; }
        }
    }

    internal static class PcScan
    {
        private static PcItem New(PcKind kind, bool high, string arg1, string detail)
        {
            PcItem i = new PcItem();
            i.Kind = kind;
            i.High = high;
            i.Arg1 = arg1;
            i.Detail = detail;
            return i;
        }

        // Ổ chỉ đọc thật (công tắc ghi/BitLocker/chính sách) thì không có cách
        // sửa bằng phần mềm. Khoá ghi do ShieldGate bật thì PcScan.Fix tạm mở
        // được, nên vẫn tính là sửa được.
        internal static bool DriveManual(bool readOnly, bool canWrite, bool canPause)
        {
            if (readOnly) return true;
            return !canWrite && !canPause;
        }

        internal static bool DriveWritableForFix(string root)
        {
            if (string.IsNullOrEmpty(root)) return false;
            bool readOnly = Native.IsReadOnlyVolume(root);
            bool canWrite = !readOnly && Native.CanWrite(root);
            bool canPause = Policy.CanPauseWriteProtect;
            return !DriveManual(readOnly, canWrite, canPause);
        }

        // Một mục trên ổ cần tạm mở khoá ghi trong lúc sửa.
        internal static bool NeedsWritePause(IList<PcItem> items)
        {
            if (items == null) return false;
            foreach (PcItem f in items)
            {
                if (f == null) continue;
                switch (f.Kind)
                {
                    case PcKind.DriveShortcut:
                    case PcKind.DriveExe:
                    case PcKind.DriveMarker:
                    case PcKind.DriveFakeFolder:
                    case PcKind.DriveHiddenFolder:
                        return true;
                }
            }
            return false;
        }

        private static void MarkDriveManual(PcItem item, string root)
        {
            if (item == null || string.IsNullOrEmpty(root)) return;
            if (DriveWritableForFix(root)) return;
            item.ManualReason = S.Pc.DriveLocked;
        }

        public static List<PcItem> Detect(Action<string> stage, Func<bool> cancelled, Action<int> progress = null)
        {
            List<PcItem> list = new List<PcItem>();
            RegistryHive[] hives = { RegistryHive.CurrentUser, RegistryHive.LocalMachine };
            string[] runPaths =
            {
                @"Software\Microsoft\Windows\CurrentVersion\Run",
                @"Software\Microsoft\Windows\CurrentVersion\RunOnce",
                @"Software\Microsoft\Windows\CurrentVersion\RunServices",
                @"Software\Microsoft\Windows\CurrentVersion\RunServicesOnce",
                @"Software\Wow6432Node\Microsoft\Windows\CurrentVersion\Run",
                @"Software\Wow6432Node\Microsoft\Windows\CurrentVersion\RunOnce",
                @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run"
            };

            if (stage != null) stage(S.Pc.StageStartup);
            if (progress != null) progress(4);
            foreach (RegistryHive hive in hives)
            {
                if (cancelled != null && cancelled()) return list;
                foreach (string path in runPaths)
                {
                    foreach (KeyValuePair<string, object> kv in Reg.Values(hive, path))
                    {
                        string cmd = Environment.ExpandEnvironmentVariables(Convert.ToString(kv.Value) ?? "");
                        ShieldGate.CommandCheck v = ShieldGate.Detect.CommandVerdict(cmd);
                        if (v == null) continue;
                        PcItem i = New(PcKind.RunValue, v.High, kv.Key, cmd);
                        i.Data["hive"] = hive;
                        i.Data["path"] = path;
                        i.Data["name"] = kv.Key;
                        list.Add(i);
                    }
                }
            }

            if (stage != null) stage(S.Pc.StageLogin);
            if (progress != null) progress(10);
            string wlPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon";
            object val;
            RegistryValueKind kind;
            if (Reg.Read(RegistryHive.LocalMachine, wlPath, "Shell", out val, out kind))
            {
                string shell = Convert.ToString(val);
                if (!Regex.IsMatch(shell, @"^\s*explorer\.exe(\s*,.*)?\s*$", RegexOptions.IgnoreCase))
                {
                    PcItem i = New(PcKind.WinlogonShell, true, shell, wlPath + @"\Shell");
                    i.Data["hive"] = RegistryHive.LocalMachine;
                    i.Data["path"] = wlPath;
                    i.Data["name"] = "Shell";
                    i.Data["value"] = "explorer.exe";
                    i.Data["kind"] = RegistryValueKind.String;
                    list.Add(i);
                }
            }
            if (Reg.Read(RegistryHive.LocalMachine, wlPath, "Userinit", out val, out kind))
            {
                string ui = Convert.ToString(val);
                if (ui.IndexOf("userinit.exe", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    PcItem i = New(PcKind.WinlogonUserinit, true, ui, wlPath + @"\Userinit");
                    i.Data["hive"] = RegistryHive.LocalMachine;
                    i.Data["path"] = wlPath;
                    i.Data["name"] = "Userinit";
                    i.Data["value"] = @"C:\Windows\system32\userinit.exe,";
                    i.Data["kind"] = RegistryValueKind.String;
                    list.Add(i);
                }
            }

            string appInit = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Windows";
            if (Reg.Read(RegistryHive.LocalMachine, appInit, "AppInit_DLLs", out val, out kind))
            {
                string dlls = Convert.ToString(val);
                if (!string.IsNullOrWhiteSpace(dlls))
                {
                    PcItem i = New(PcKind.AppInit, false, dlls, appInit + @"\AppInit_DLLs");
                    i.Data["hive"] = RegistryHive.LocalMachine;
                    i.Data["path"] = appInit;
                    i.Data["name"] = "AppInit_DLLs";
                    i.Data["value"] = "";
                    i.Data["kind"] = RegistryValueKind.String;
                    list.Add(i);
                }
            }

            if (cancelled != null && cancelled()) return list;
            if (stage != null) stage(S.Pc.StageDrives);
            if (progress != null) progress(18);
            string mp = @"Software\Microsoft\Windows\CurrentVersion\Explorer\MountPoints2";
            foreach (string child in Reg.SubKeys(RegistryHive.CurrentUser, mp))
            {
                string cmdPath = mp + "\\" + child + @"\shell\open\command";
                if (!Reg.Read(RegistryHive.CurrentUser, cmdPath, "", out val, out kind)) continue;
                string cmd = Convert.ToString(val);
                if (string.IsNullOrWhiteSpace(cmd)) continue;
                ShieldGate.CommandCheck v = ShieldGate.Detect.CommandVerdict(Environment.ExpandEnvironmentVariables(cmd));
                if (v == null) continue;
                PcItem i = New(PcKind.MountPoint, v.High, child, cmd);
                i.Data["hive"] = RegistryHive.CurrentUser;
                i.Data["path"] = mp + "\\" + child;
                list.Add(i);
            }

            List<string> startup = new List<string>();
            startup.Add(Environment.GetFolderPath(Environment.SpecialFolder.Startup));
            startup.Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup));
            foreach (string dir in startup)
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    ScanStartupDir(dir, list);

            if (stage != null) stage(S.Pc.StageTasks);
            if (progress != null) progress(26);
            ScanTasks(list);

            if (cancelled != null && cancelled()) return list;
            if (stage != null) stage(S.Pc.StageProcesses);
            if (progress != null) progress(34);
            try
            {
                foreach (ManagementObject mo in ScriptProcesses())
                {
                    try
                    {
                        int pid = Convert.ToInt32(mo["ProcessId"]);
                        string name = Convert.ToString(mo["Name"]);
                        string cmd = Convert.ToString(mo["CommandLine"]) ?? "";
                        ShieldGate.CommandCheck v = ShieldGate.Detect.CommandVerdict(cmd);
                        if (v != null && v.High)
                        {
                            PcItem i = New(PcKind.Process, true, name, cmd + "  [PID " + pid + "]");
                            i.Data["pid"] = pid;
                            i.Data["path"] = Convert.ToString(mo["ExecutablePath"]) ?? "";
                            list.Add(i);
                        }
                    }
                    catch { }
                    finally { try { mo.Dispose(); } catch { } }
                }
            }
            catch { }

            if (progress != null) progress(42);
            ScanDropDirs(list);
            ScanPayloadTrees(list);
            ScanImpostors(list);
            ScanOddProcesses(list);
            if (stage != null) stage(S.Pc.StageServices);
            if (progress != null) progress(52);
            ScanServices(list);
            LinkProcessesToPayloads(list);
            ScanUserProcesses(list);
            ScanImpostorChildren(list);

            // Cac o dia va thu muc nguoi dung: noi virus tha shortcut/thu muc gia
            // va giau du lieu. Quet goc o de tim ban sao tren may bi nhiem.
            if (cancelled != null && cancelled()) return list;
            if (stage != null) stage(S.Pc.StageDrives);
            if (progress != null) progress(64);
            ScanDriveRoots(list);
            ScanDriveShortcuts(list);
            ScanUserFolders(list);

            // Tệp đã bị cách ly mà vẫn có mặt: ghi rõ để người dùng biết phải
            // xử lý nguồn (tiến trình/tác vụ) chứ không chỉ cách ly lại.
            ScanResurrected(list, Settings.RecentPcQuarantinePaths(10));

            // WMI co the chay script moi khi cam USB ma khong co tien trinh thuong tru.
            if (cancelled != null && cancelled()) return list;
            if (stage != null) stage(S.Pc.StageWmi);
            if (progress != null) progress(80);
            ScanWmi(list);
            ScanLnkAssoc(list);

            // Registry: các khoá File Explorer bị virus phá hoại hoặc ghi đè.
            if (cancelled != null && cancelled()) return list;
            if (stage != null) stage(S.Pc.StageRegistry);
            if (progress != null) progress(90);
            ScanRegistry(list);

            if (stage != null) stage(S.Pc.StageDefender);
            if (progress != null) progress(96);
            try
            {
                ManagementScope scope = new ManagementScope(@"\\.\root\Microsoft\Windows\Defender");
                scope.Connect();
                ManagementObjectSearcher searcher = new ManagementObjectSearcher(scope,
                    new ObjectQuery("SELECT RealTimeProtectionEnabled FROM MSFT_MpComputerStatus"));
                searcher.Options.Timeout = TimeSpan.FromSeconds(10);
                foreach (ManagementObject mo in searcher.Get())
                {
                    try
                    {
                        bool rtp = Convert.ToBoolean(mo["RealTimeProtectionEnabled"]);
                        if (!rtp) list.Add(New(PcKind.Defender, true, "", "RealTimeProtectionEnabled = false"));
                    }
                    catch { }
                    finally { try { mo.Dispose(); } catch { } }
                }
            }
            catch { }

            if (progress != null) progress(100);
            list.Sort(delegate(PcItem a, PcItem b) { return (a.High ? 0 : 1).CompareTo(b.High ? 0 : 1); });
            return list;
        }

        private static IEnumerable<ManagementObject> ScriptProcesses()
        {
            ManagementObjectCollection col = null;
            try
            {
                ManagementScope scope = new ManagementScope(@"\\.\root\cimv2");
                scope.Connect();
                ManagementObjectSearcher s = new ManagementObjectSearcher(scope, new ObjectQuery(
                    "SELECT ProcessId, Name, CommandLine, ExecutablePath FROM Win32_Process " +
                    "WHERE Name='wscript.exe' OR Name='cscript.exe' OR Name='mshta.exe'"));
                s.Options.Timeout = TimeSpan.FromSeconds(10);
                col = s.Get();
            }
            catch { }
            if (col == null) yield break;
            foreach (ManagementBaseObject o in col)
            {
                ManagementObject mo = o as ManagementObject;
                if (mo != null) yield return mo;
            }
        }

        // Tep .exe tha thang vao AppData / Temp / ProgramData: cach virus shortcut hay dung.
        private static void ScanDropDirs(List<PcItem> findings)
        {
            foreach (string dir in ShieldGate.Detect.DropDirs())
            {
                string[] files;
                try { files = Directory.GetFiles(dir); }
                catch { continue; }
                foreach (string path in files)
                {
                    try
                    {
                        // Ký tự NTFS như ">" làm Path.GetExtension/GetFileName ném
                        // lỗi; dùng bản đọc chuỗi của Detect.
                        string ext = ShieldGate.Detect.Ext(path);
                        if (ext != ".exe" && ext != ".scr" && ext != ".com" && ext != ".pif") continue;
                        string leaf = ShieldGate.Detect.Leaf(path).ToLowerInvariant();
                        FileAttributes a = File.GetAttributes(path);
                        bool hid = (a & (FileAttributes.Hidden | FileAttributes.System)) != 0;
                        string why = null;
                        if (ShieldGate.Detect.SystemNames.Contains(leaf)) why = "fake-system-name";
                        // 1.exe trong %TEMP% là payload của mẫu shortcut đang gặp;
                        // không cần thuộc tính ẩn vì bản mới để tệp hiện rõ.
                        else if (Regex.IsMatch(leaf, @"^\d{1,3}\.(exe|scr|com|pif)$")
                                 && !ShieldGate.Detect.IsSigned(path))
                            why = "odd-exe-name";
                        // Bản sao tên ngẫu nhiên thả ngay trong %APPDATA%/Temp.
                        // Mẫu 12/2026 để spoolsv.exe giả và tiến trình con
                        // "bZBADQW@D[NB^]NEK>A^" cùng thư mục.
                        else if (ShieldGate.Detect.IsRandomName(path)
                                 && !ShieldGate.Detect.IsSigned(path))
                            why = "random-exe-name";
                        else if (hid && !ShieldGate.Detect.IsSigned(path)) why = "hidden-unsigned-exe";
                        if (why == null) continue;
                        PcItem i = New(PcKind.DroppedFile, true, ShieldGate.Detect.Leaf(path), why + "  ->  " + path);
                        i.Data["path"] = path;
                        i.Data["root"] = dir;
                        findings.Add(i);
                    }
                    catch { }
                }
            }
        }

        // Ban sao goi payload/thu muc gia trong cac thu muc nguoi dung ghi duoc
        // (AppData, Temp, ProgramData, Public). Virus thuong chep ca cay vao day
        // de chay lai sau khi USB rut ra.
        private static void ScanPayloadTrees(List<PcItem> findings)
        {
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PcItem x in findings)
            {
                string p = Str(x, "path");
                if (p.Length > 0) seen.Add(p);
                if (x.Kind == PcKind.DriveFakeFolder)
                {
                    string fr = Str(x, "root"), ff = Str(x, "folder");
                    if (fr.Length > 0 && ff.Length > 0)
                        seenDirs.Add(System.IO.Path.Combine(fr, ff));
                }
            }

            List<string> candidates = new List<string>(ShieldGate.Detect.DropDirs());
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (profile.Length > 0)
                candidates.Add(System.IO.Path.Combine(profile, "Downloads"));
            candidates.Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            candidates.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            candidates.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
            candidates.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
            candidates.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));

            List<string> roots = new List<string>();
            foreach (string d in candidates)
            {
                string dd = (d ?? "").TrimEnd('\\');
                if (dd.Length == 0 || !Directory.Exists(dd)) continue;
                bool under = false;
                foreach (string r in roots)
                    if (ShieldGate.Detect.IsUnder(dd, r)) { under = true; break; }
                if (!under) roots.Add(dd);
            }

            foreach (string dir in roots)
            {
                List<string> fakeDirs = new List<string>();
                List<TreeItem> files = new List<TreeItem>();
                try
                {
                    foreach (TreeItem t in Tree.Walk(dir, null, 6000, 15, 4))
                    {
                        if (t.IsDir)
                        {
                            bool nested = false;
                            foreach (string fd in fakeDirs)
                                if (ShieldGate.Detect.IsUnder(t.Path, fd)) { nested = true; break; }
                            if (nested) continue;
                            ShieldGate.Detect.FolderCheck fc =
                                ShieldGate.Detect.CheckFolder(t.Path, t.Name);
                            if (fc == null || !fc.Strong) continue;
                            if (!seenDirs.Add(t.Path))
                            {
                                // Thu muc da duoc bao o lan quet truoc (cac thu muc
                                // nguoi dung long nhau); van ghi nho de bo qua tep ben trong.
                                fakeDirs.Add(t.Path);
                                continue;
                            }
                            PcItem i = New(PcKind.DriveFakeFolder, true, t.Name,
                                           t.Path + "  ->  " + fc.Code);
                            i.Data["root"] = ShieldGate.Detect.DirName(t.Path);
                            i.Data["folder"] = t.Name;
                            findings.Add(i);
                            fakeDirs.Add(t.Path);
                        }
                        else files.Add(t);
                    }
                }
                catch { }

                foreach (TreeItem t in files)
                {
                    if (seen.Contains(t.Path)) continue;
                    bool inFake = false;
                    foreach (string fd in fakeDirs)
                        if (ShieldGate.Detect.IsUnder(t.Path, fd)) { inFake = true; break; }
                    if (inFake) continue;
                    bool payload = ShieldGate.Detect.IsPayloadFile(t.Path);
                    bool odd = !payload
                        && Regex.IsMatch(t.Name, @"^\d{1,3}\.(exe|scr|com|pif)$",
                                         RegexOptions.IgnoreCase)
                        && !ShieldGate.Detect.IsSigned(t.Path);
                    // Tên ngẫu nhiên chỉ xét tệp chạy được/script: máy chú 12/2026
                    // có 1.613 mục "random-exe-name" nhưng toàn tài liệu .doc/.docx,
                    // tệp tạm Word, cache .db/.icm và lối tắt Recent - không mục
                    // nào là payload. Tên do máy đặt không đủ để cách ly dữ liệu.
                    bool random = !payload && !odd
                        && ShieldGate.Detect.IsRunnableFile(t.Name)
                        && ShieldGate.Detect.IsRandomName(t.Name)
                        && !ShieldGate.Detect.IsSigned(t.Path);
                    if (!payload && !odd && !random) continue;
                    PcItem i = New(PcKind.DroppedFile, true, t.Name,
                                   (payload ? "payload-bundle  ->  "
                                            : (odd ? "odd-exe-name  ->  " : "random-exe-name  ->  "))
                                   + t.Path);
                    i.Data["path"] = t.Path;
                    i.Data["root"] = ShieldGate.Detect.DirName(t.Path);
                    findings.Add(i);
                    seen.Add(t.Path);
                }
            }

            // Goc ho so nguoi dung: chi xem cac thu muc con truc tiep, vi
            // AppData/Desktop/Downloads da duoc quet o tren.
            if (profile.Length > 0)
            {
                try
                {
                    foreach (TreeItem t in Tree.Walk(profile, null, 2000, 10, 0))
                    {
                        if (!t.IsDir || !seenDirs.Add(t.Path)) continue;
                        ShieldGate.Detect.FolderCheck fc =
                            ShieldGate.Detect.CheckFolder(t.Path, t.Name);
                        if (fc == null || !fc.Strong) continue;
                        PcItem i = New(PcKind.DriveFakeFolder, true, t.Name,
                                       t.Path + "  ->  " + fc.Code);
                        i.Data["root"] = profile;
                        i.Data["folder"] = t.Name;
                        findings.Add(i);
                    }
                }
                catch { }
            }
        }

        // Tien trinh mang ten tien trinh he thong (svchost.exe...) nhung chay ngoai thu muc Windows.
        private static void ScanImpostors(List<PcItem> findings)
        {
            try
            {
                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                List<string> conds = new List<string>();
                foreach (string n in ShieldGate.Detect.SystemNames) conds.Add("Name='" + n + "'");
                ManagementScope scope = new ManagementScope(@"\\.\root\cimv2");
                scope.Connect();
                ManagementObjectSearcher s = new ManagementObjectSearcher(scope, new ObjectQuery(
                    "SELECT ProcessId, Name, ExecutablePath FROM Win32_Process WHERE " +
                    string.Join(" OR ", conds.ToArray())));
                s.Options.Timeout = TimeSpan.FromSeconds(10);
                foreach (ManagementBaseObject o in s.Get())
                {
                    ManagementObject mo = o as ManagementObject;
                    if (mo == null) continue;
                    try
                    {
                        string path = Convert.ToString(mo["ExecutablePath"]);
                        if (string.IsNullOrEmpty(path)) continue;
                        if (path.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                        int pid = Convert.ToInt32(mo["ProcessId"]);
                        PcItem i = New(PcKind.FakeProcess, true, Convert.ToString(mo["Name"]),
                                       path + "  [PID " + pid + "]");
                        i.Data["pid"] = pid;
                        i.Data["path"] = path;
                        findings.Add(i);
                    }
                    catch { }
                    finally { try { mo.Dispose(); } catch { } }
                }
            }
            catch { }
        }

        // Tien trinh chay tu USB hoac tu thu muc nguoi dung voi ten dang so (1.exe,
        // 2.exe...) va khong co chu ky: dau hieu payload cua virus shortcut.
        private static void ScanOddProcesses(List<PcItem> findings)
        {
            try
            {
                string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                ManagementScope scope = new ManagementScope(@"\\.\root\cimv2");
                scope.Connect();
                ManagementObjectSearcher s = new ManagementObjectSearcher(scope, new ObjectQuery(
                    "SELECT ProcessId, Name, ExecutablePath FROM Win32_Process"));
                s.Options.Timeout = TimeSpan.FromSeconds(10);
                foreach (ManagementBaseObject o in s.Get())
                {
                    ManagementObject mo = o as ManagementObject;
                    if (mo == null) continue;
                    try
                    {
                        string path = Convert.ToString(mo["ExecutablePath"]);
                        if (string.IsNullOrEmpty(path)) continue;
                        if (path.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                        string leaf = ShieldGate.Detect.Leaf(path).ToLowerInvariant();
                        bool odd = Regex.IsMatch(leaf, @"^\d{1,3}\.(exe|scr|com|pif)$");
                        bool removable = false;
                        try
                        {
                            if (path.Length > 2 && path[1] == ':')
                                removable = new DriveInfo(path.Substring(0, 1)).DriveType == DriveType.Removable;
                        }
                        catch { }
                        if (!odd && !removable) continue;
                        // Ung dung di dong co chu ky hop le (ke ca tren USB) khong phai
                        // payload; ngoai le la tep trung ten/hash cua mau da thu thap.
                        if (!odd && !ShieldGate.Detect.IsPayloadFile(path)
                            && ShieldGate.Detect.IsSigned(path)) continue;
                        int pid = Convert.ToInt32(mo["ProcessId"]);
                        PcItem i = New(PcKind.FakeProcess, true, Convert.ToString(mo["Name"]),
                                       path + "  [PID " + pid + "]" +
                                       (removable ? " (chay tu USB)" : " (ten dang so)"));
                        i.Data["pid"] = pid;
                        i.Data["path"] = path;
                        findings.Add(i);
                    }
                    catch { }
                    finally { try { mo.Dispose(); } catch { } }
                }
            }
            catch { }
        }

        // Dich vu/driver khong nam trong Windows hay Program Files: day la cach
        // thuong tru pho bien cua virus de tu khoi dong lai sau moi lan don.
        private static void ScanServices(List<PcItem> findings)
        {
            try
            {
                using (RegistryKey root = Registry.LocalMachine.OpenSubKey(
                           @"SYSTEM\CurrentControlSet\Services"))
                {
                    if (root == null) return;
                    string[] names;
                    try { names = root.GetSubKeyNames(); }
                    catch { return; }
                    foreach (string name in names)
                    {
                        try
                        {
                            using (RegistryKey k = root.OpenSubKey(name))
                            {
                                if (k == null) continue;
                                string image = Convert.ToString(k.GetValue("ImagePath")) ?? "";
                                if (image.Length == 0) continue;
                                int start = ToInt(k.GetValue("Start"), 3);
                                int type = ToInt(k.GetValue("Type"), 1);
                                if (!ServiceSuspicious(name, image, start, type)) continue;
                                string exe = ServiceImagePath(image);
                                PcItem i = New(PcKind.Service, true, name,
                                    image + "  [Start " + start + ", Type " + type + "]");
                                i.Data["name"] = name;
                                i.Data["image"] = exe;
                                findings.Add(i);

                                // Tep chay cua dich vu cung phai roi khoi may, nhung
                                // chi sau khi dich vu da dung (FixPass 0 truoc pass 3).
                                if (exe.Length > 0 && File.Exists(exe))
                                {
                                    bool dup = false;
                                    foreach (PcItem x in findings)
                                        if (string.Equals(Str(x, "path"), exe,
                                                          StringComparison.OrdinalIgnoreCase))
                                        { dup = true; break; }
                                    if (!dup)
                                    {
                                        PcItem f = New(PcKind.DroppedFile, true,
                                            ShieldGate.Detect.Leaf(exe),
                                            "service-image  ->  " + exe);
                                        f.Data["path"] = exe;
                                        f.Data["root"] = ShieldGate.Detect.DirName(exe);
                                        findings.Add(f);
                                    }
                                }
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        // Chi bao dich vu co ImagePath ra khoi Windows/Program Files. Dich vu lanh
        // manh thuong nam trong hai thu muc do; file .sys cua driver cung vay.
        internal static bool ServiceSuspicious(string name, string imagePath, int start, int type)
        {
            if (start == 4 || type <= 0) return false;
            string exe = ServiceImagePath(imagePath);
            if (exe.Length == 0) return false;
            string lower = exe.ToLowerInvariant();
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows)
                                      .TrimEnd('\\').ToLowerInvariant();
            if (win.Length > 0 && lower.StartsWith(win + "\\")) return false;
            if (Regex.IsMatch(lower, @"^[a-z]:\\program files( \(x86\))?\\")) return false;

            // Windows Defender dat engine trong ProgramData\Microsoft\Windows Defender.
            // Do la dich vu cua Windows, khong phai virus; nham o day se de xuat xoa
            // dung thanh phan bao ve cua may.
            if (lower.IndexOf(@"\windows defender\", StringComparison.Ordinal) >= 0) return false;
            string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData)
                                       .TrimEnd('\\').ToLowerInvariant();
            if (common.Length > 0 && lower.StartsWith(common + @"\microsoft\")) return false;

            if (Regex.IsMatch(lower,
                    @"\\(appdata|temp|programdata|users\\public|downloads|desktop|documents)\\"))
            {
                // Bo bao ve hop phap (vd AgentFMC/MiAV trong Users\Public\Documents)
                // tung bi bao 4 dich vu + 4 anh dich vu. Neu tep co chu ky hop le,
                // ten binh thuong va khong trung mau payload thi bo qua; tep thieu
                // chu ky, ten so/ngau nhien hoac trung payload van bi bao.
                if (lower.IndexOf(@"\users\public\", StringComparison.Ordinal) >= 0)
                {
                    bool exists = false;
                    try { exists = File.Exists(exe); }
                    catch { }
                    bool signed = exists && ShieldGate.Detect.IsSigned(exe);
                    if (ServiceBenignSignedInPublic(exe, exists, signed)) return false;
                }
                return true;
            }
            if (exe.IndexOf('\\') < 0) return true;
            // Duong dan la khac (D:\Apps, C:\Tools...): chi bao khi tep khong co
            // chu ky so, vi trinh cai dat hop le co the dat dich vu o day.
            try
            {
                if (!File.Exists(exe)) return true;
                return !ShieldGate.Detect.IsSigned(exe);
            }
            catch { return true; }
        }

        // Dich vu dat trong Users\Public la bat thuong, nhung mot so bo bao ve/
        // quan ly hop phap cai vao Documents cua Public. Chi tha khi tep ton tai,
        // chu ky xac minh duoc, ten khong phai dang so/ngau nhien va khong trung
        // ten/kich thuoc/hash payload. Tach rieng de self-test kiem duoc ca nhanh
        // chu ky ma khong phai tao tep co chu ky that.
        internal static bool ServiceBenignSignedInPublic(string exe, bool exists, bool signed)
        {
            if (!exists || !signed || string.IsNullOrEmpty(exe)) return false;
            string lower = exe.ToLowerInvariant();
            if (lower.IndexOf(@"\users\public\", StringComparison.Ordinal) < 0) return false;
            string leaf = ShieldGate.Detect.Leaf(exe);
            if (ShieldGate.Detect.PayloadNames.Contains(leaf)) return false;
            if (Regex.IsMatch(leaf, @"^\d{1,3}\.(exe|scr|com|pif)$", RegexOptions.IgnoreCase))
                return false;
            if (ShieldGate.Detect.IsRandomName(leaf)) return false;
            try { if (ShieldGate.Detect.IsPayloadFile(exe)) return false; }
            catch { return false; }
            return true;
        }

        // ImagePath co the la "\??\C:\...", "%SystemRoot%\...", co ngoac kep va
        // tham so (svchost.exe -k netsvcs). Tra ve dung duong dan tep chay.
        internal static string ServiceImagePath(string image)
        {
            string s = (image ?? "").Trim();
            if (s.Length == 0) return "";
            s = Environment.ExpandEnvironmentVariables(s);
            if (s.StartsWith(@"\??\", StringComparison.Ordinal)) s = s.Substring(4);
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (s.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
                s = System.IO.Path.Combine(win, s.Substring(12));
            if (s.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase))
                s = System.IO.Path.Combine(win, s);
            if (s.StartsWith("\"", StringComparison.Ordinal))
            {
                int end = s.IndexOf('"', 1);
                if (end > 1) s = s.Substring(1, end - 1);
            }
            else
            {
                Match m = Regex.Match(s, @"^(.*?\.(exe|sys|dll))(\s|$)",
                                      RegexOptions.IgnoreCase);
                if (m.Success) s = m.Groups[1].Value;
                else
                {
                    int sp = s.IndexOf(' ');
                    if (sp > 0) s = s.Substring(0, sp);
                }
            }
            return s.Trim();
        }

        private static int ToInt(object value, int fallback)
        {
            try { return Convert.ToInt32(value); }
            catch { return fallback; }
        }

        // Tiến trình đang chạy từ chính thư mục chứa payload/thư mục giả. Đây là
        // ứng viên ghi lại shortcut sau mỗi lần dọn: nếu chỉ cách ly tệp, vòng
        // quét nền sẽ lặp mãi (nhật ký máy bệnh 05/11: 50 lần trong 27 phút).
        // Bộ lọc theo tên (wscript/mshta, tên hệ thống giả, tên số) bỏ sót exe
        // lạ hoặc exe có chữ ký bị lợi dụng, nên phải nối theo thư mục.
        internal static List<string> PayloadDirs(IList<PcItem> findings)
        {
            List<string> dirs = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (findings == null) return dirs;
            foreach (PcItem x in findings)
            {
                if (x == null) continue;
                string d = "";
                if (x.Kind == PcKind.DriveFakeFolder)
                {
                    string root = Str(x, "root"), folder = Str(x, "folder");
                    if (root.Length > 0 && folder.Length > 0)
                        d = root.TrimEnd('\\') + "\\" + folder;
                }
                else
                {
                    // Chi noi theo tep payload thuc su (ten/kich thuoc/hash).
                    // Truoc day moi thu muc cua PcKind.Service cung duoc them vao
                    // day, nen chi vi mot dich vu nam ngoai Windows/Program Files
                    // ma moi tien trinh trong thu muc do bi bao FakeProcess
                    // "(chay tu thu muc co payload)" va them DroppedFile trung,
                    // du trong thu muc khong co payload nao (AgentFMC 12/2026).
                    string p = Str(x, "path");
                    if (p.Length == 0) continue;
                    if (!ShieldGate.Detect.IsPayloadFile(p)) continue;
                    d = ShieldGate.Detect.DirName(p);
                }
                d = d.TrimEnd('\\');
                if (d.Length == 0 || !seen.Add(d)) continue;
                dirs.Add(d);
            }
            return dirs;
        }

        private static void LinkProcessesToPayloads(List<PcItem> findings)
        {
            List<string> dirs = PayloadDirs(findings);
            HashSet<int> known = new HashSet<int>();
            HashSet<string> knownFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PcItem x in findings)
            {
                if (x.Kind == PcKind.Process || x.Kind == PcKind.FakeProcess)
                {
                    int id;
                    if (x.Data.ContainsKey("pid") && int.TryParse(Convert.ToString(x.Data["pid"]), out id))
                        known.Add(id);
                }
                string p = Str(x, "path");
                if (p.Length > 0) knownFiles.Add(p);
            }
            if (dirs.Count == 0) return;

            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            int self = Process.GetCurrentProcess().Id;
            try
            {
                ManagementScope scope = new ManagementScope(@"\\.\root\cimv2");
                scope.Connect();
                ManagementObjectSearcher s = new ManagementObjectSearcher(scope, new ObjectQuery(
                    "SELECT ProcessId, Name, ExecutablePath FROM Win32_Process"));
                s.Options.Timeout = TimeSpan.FromSeconds(10);
                foreach (ManagementBaseObject o in s.Get())
                {
                    ManagementObject mo = o as ManagementObject;
                    if (mo == null) continue;
                    try
                    {
                        string path = Convert.ToString(mo["ExecutablePath"]);
                        if (string.IsNullOrEmpty(path)) continue;
                        if (path.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                        int pid = Convert.ToInt32(mo["ProcessId"]);
                        if (pid == self || known.Contains(pid)) continue;
                        string dir = ShieldGate.Detect.DirName(path);
                        bool hit = false;
                        foreach (string d in dirs)
                        {
                            if (string.Equals(dir, d, StringComparison.OrdinalIgnoreCase)
                                || ShieldGate.Detect.IsUnder(path, d)) { hit = true; break; }
                        }
                        if (!hit) continue;

                        PcItem i = New(PcKind.FakeProcess, true, Convert.ToString(mo["Name"]),
                                       path + "  [PID " + pid + "]  (chay tu thu muc co payload)");
                        i.Data["pid"] = pid;
                        i.Data["path"] = path;
                        findings.Add(i);
                        known.Add(pid);

                        // Tệp chạy của tiến trình cũng là mã độc: đưa vào danh sách
                        // để cách ly sau khi tiến trình đã dừng.
                        if (!knownFiles.Contains(path))
                        {
                            PcItem f = New(PcKind.DroppedFile, true, ShieldGate.Detect.Leaf(path),
                                           "process-image  ->  " + path);
                            f.Data["path"] = path;
                            f.Data["root"] = dir;
                            findings.Add(f);
                            knownFiles.Add(path);
                        }
                    }
                    catch { }
                    finally { try { mo.Dispose(); } catch { } }
                }
            }
            catch { }
        }


        // Tiến trình chạy từ thư mục người dùng ghi được. Bộ lọc cũ chỉ bắt tên
        // số/ổ rời nên bỏ sót opera.exe (có chữ ký) chạy cạnh adback.dat trong
        // ProgramData — nguồn ghi lại adback.dat sau mỗi lần cách ly.
        private static void ScanUserProcesses(List<PcItem> findings)
        {
            HashSet<int> known = new HashSet<int>();
            HashSet<string> knownFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PcItem x in findings)
            {
                if (x.Kind == PcKind.Process || x.Kind == PcKind.FakeProcess)
                {
                    int id;
                    if (x.Data.ContainsKey("pid") && int.TryParse(Convert.ToString(x.Data["pid"]), out id))
                        known.Add(id);
                }
                string p = Str(x, "path");
                if (p.Length > 0) knownFiles.Add(p);
            }
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string selfPath = "";
            try { selfPath = Process.GetCurrentProcess().MainModule.FileName; }
            catch { }
            int self = Process.GetCurrentProcess().Id;
            try
            {
                ManagementScope scope = new ManagementScope(@"\\.\root\cimv2");
                scope.Connect();
                ManagementObjectSearcher s = new ManagementObjectSearcher(scope, new ObjectQuery(
                    "SELECT ProcessId, Name, ExecutablePath FROM Win32_Process"));
                s.Options.Timeout = TimeSpan.FromSeconds(10);
                foreach (ManagementBaseObject o in s.Get())
                {
                    ManagementObject mo = o as ManagementObject;
                    if (mo == null) continue;
                    try
                    {
                        string path = Convert.ToString(mo["ExecutablePath"]);
                        if (string.IsNullOrEmpty(path)) continue;
                        if (path.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                        if (string.Equals(path, selfPath, StringComparison.OrdinalIgnoreCase)) continue;
                        if (Paths.IsUnder(path, Paths.Root)) continue;
                        if (!ShieldGate.Detect.IsUserWritablePath(path)) continue;
                        int pid = Convert.ToInt32(mo["ProcessId"]);
                        if (pid == self || known.Contains(pid)) continue;
                        string leaf = ShieldGate.Detect.Leaf(path).ToLowerInvariant();
                        bool numeric = Regex.IsMatch(leaf, @"^\d{1,3}\.(exe|scr|com|pif)$");
                        bool sibling = ShieldGate.Detect.HasPayloadSibling(
                            ShieldGate.Detect.DirName(path));
                        bool unsigned = !ShieldGate.Detect.IsSigned(path);
                        bool temp = Regex.IsMatch(path.ToLowerInvariant(),
                            @"\\(temp|programdata)\\");
                        // Tên ngẫu nhiên ("bZBADQW@D[NB^]NEK>A^") và ảnh đã bị xoá
                        // khỏi đĩa nhưng tiến trình vẫn chạy: bộ lọc cũ chỉ xét tên
                        // số/cạnh payload/nằm trong Temp nên bỏ sót cả hai. Ảnh đã
                        // mất thì không thể cách ly, chỉ dừng được tiến trình.
                        // Chữ ký hợp lệ thì bỏ qua: phần mềm thật lắm khi có tên lạ.
                        bool random = ShieldGate.Detect.IsRandomName(path)
                                      && !ShieldGate.Detect.IsSigned(path);
                        bool gone = false;
                        try { gone = !File.Exists(path); } catch { }
                        // Ảnh của tiến trình vừa bị cách ly mà tiến trình vẫn chạy:
                        // chính nó đang giữ/ghi lại payload. Nhật ký máy bệnh 3:
                        // opera.exe bị cách ly nhưng adback.dat trở lại sau 23 giây.
                        bool ghost = Settings.PcReinfectCount(path, 10) > 0;
                        // Ảnh đã mất chỉ đáng ngờ khi tên ngẫu nhiên hoặc nằm trong
                        // Temp/ProgramData/cạnh payload: ứng dụng tự cập nhật cũng có
                        // thể xoá ảnh đang chạy (Teams, Chrome trong AppData).
                        bool goneSuspect = gone && (random || temp || sibling);
                        // Chỉ báo khi có dấu hiệu mạnh: tên số/ngẫu nhiên, cạnh
                        // payload, ảnh đã bị cách ly hoặc đã mất, hoặc không chữ ký
                        // trong Temp/ProgramData. Ứng dụng portable có chữ ký ở
                        // Downloads/Desktop không bị làm phiền.
                        if (!numeric && !sibling && !ghost && !random && !goneSuspect
                            && !(unsigned && temp)) continue;

                        string code = sibling ? "sideload-process"
                                    : ghost ? "reinfected-payload"
                                    : goneSuspect ? "deleted-image"
                                    : random ? "random-image-name"
                                    : numeric ? "odd-exe-name"
                                    : "unsigned-image-in-drop-folder";
                        PcItem i = New((sibling || ghost) ? PcKind.SideloadProcess : PcKind.FakeProcess,
                            true, Convert.ToString(mo["Name"]),
                            path + "  [PID " + pid + "]  (" + code + ")");
                        i.Data["pid"] = pid;
                        i.Data["path"] = path;
                        findings.Add(i);
                        known.Add(pid);

                        if (!gone && !knownFiles.Contains(path))
                        {
                            PcItem f = New(PcKind.DroppedFile, true,
                                ShieldGate.Detect.Leaf(path),
                                "process-image  ->  " + path);
                            f.Data["path"] = path;
                            f.Data["root"] = ShieldGate.Detect.DirName(path);
                            findings.Add(f);
                            knownFiles.Add(path);
                        }
                    }
                    catch { }
                    finally { try { mo.Dispose(); } catch { } }
                }
            }
            catch { }
        }

        // Tiến trình con của một tiến trình đã bị đánh dấu. Mẫu 12/2026 giữ hai
        // bản: spoolsv.exe giả trong %APPDATA% và một bản sao tên ngẫu nhiên;
        // giết một bản thì bản kia bật lại nên người dùng thấy "xoá là hồi sinh".
        // Con của spoolsv.exe (tiến trình không sinh con) hoặc của bất kỳ mục
        // mạo danh nào cũng là mục cần dừng, dù tên có vẻ hợp lệ.
        private static void ScanImpostorChildren(List<PcItem> findings)
        {
            HashSet<int> flagged = new HashSet<int>();
            HashSet<string> knownFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PcItem x in findings)
            {
                if (x.Kind == PcKind.Process || x.Kind == PcKind.FakeProcess
                    || x.Kind == PcKind.SideloadProcess)
                {
                    int id;
                    if (x.Data.ContainsKey("pid")
                        && int.TryParse(Convert.ToString(x.Data["pid"]), out id) && id > 0)
                        flagged.Add(id);
                }
                string p = Str(x, "path");
                if (p.Length > 0) knownFiles.Add(p);
            }
            if (flagged.Count == 0) return;

            List<ProcLink> all = new List<ProcLink>();
            try
            {
                ManagementScope scope = new ManagementScope(@"\\.\root\cimv2");
                scope.Connect();
                ManagementObjectSearcher s = new ManagementObjectSearcher(scope, new ObjectQuery(
                    "SELECT ProcessId, ParentProcessId, Name, ExecutablePath FROM Win32_Process"));
                s.Options.Timeout = TimeSpan.FromSeconds(10);
                foreach (ManagementBaseObject o in s.Get())
                {
                    ManagementObject mo = o as ManagementObject;
                    if (mo == null) continue;
                    try
                    {
                        ProcLink p = new ProcLink();
                        p.Pid = Convert.ToInt32(mo["ProcessId"]);
                        p.Parent = Convert.ToInt32(mo["ParentProcessId"]);
                        p.Name = Convert.ToString(mo["Name"]);
                        p.Path = Convert.ToString(mo["ExecutablePath"]) ?? "";
                        all.Add(p);
                    }
                    catch { }
                    finally { try { mo.Dispose(); } catch { } }
                }
            }
            catch { return; }

            string selfPath = "";
            try { selfPath = Process.GetCurrentProcess().MainModule.FileName; }
            catch { }
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            foreach (int pid in ImpostorChildren(flagged, all, 200))
            {
                ProcLink p = null;
                foreach (ProcLink x in all)
                    if (x.Pid == pid) { p = x; break; }
                if (p == null) continue;
                // Cùng ảnh với tiến trình đã bị đánh dấu (trình duyệt tạo nhiều
                // tiến trình con từ một opera.exe): dừng theo ảnh đã đủ, thêm mục
                // chỉ làm danh sách dài và trùng.
                if (p.Path.Length > 0 && knownFiles.Contains(p.Path)) continue;
                if (p.Path.Length > 0)
                {
                    if (string.Equals(p.Path, selfPath, StringComparison.OrdinalIgnoreCase)) continue;
                    if (win.Length > 0 && p.Path.StartsWith(win + "\\",
                                                           StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                PcItem i = New(PcKind.FakeProcess, true, p.Name,
                               p.Path + "  [PID " + p.Pid + "]  (impostor-child)");
                i.Data["pid"] = p.Pid;
                i.Data["path"] = p.Path;
                findings.Add(i);

                // Ảnh của tiến trình con cũng phải rời máy; chỉ cách ly tệp trong
                // vùng người dùng ghi được và chưa có chữ ký, để không chạm tệp
                // hệ thống mà tiến trình hợp lệ lỡ sinh ra.
                bool exists = false;
                try { exists = p.Path.Length > 0 && File.Exists(p.Path); }
                catch { }
                if (!exists || knownFiles.Contains(p.Path)) continue;
                if (!ShieldGate.Detect.IsUserWritablePath(p.Path)
                    || ShieldGate.Detect.IsSigned(p.Path)) continue;
                PcItem f = New(PcKind.DroppedFile, true, ShieldGate.Detect.Leaf(p.Path),
                               "impostor-child-image  ->  " + p.Path);
                f.Data["path"] = p.Path;
                f.Data["root"] = ShieldGate.Detect.DirName(p.Path);
                findings.Add(f);
                knownFiles.Add(p.Path);
            }
        }

        internal sealed class ProcLink
        {
            public int Pid;
            public int Parent;
            public string Name = "";
            public string Path = "";
        }

        // Mở rộng tập PID theo quan hệ cha-con, tối đa limit mục. Tách khỏi phần
        // WMI để self-test kiểm được mà không cần chạy tiến trình thật.
        internal static List<int> ImpostorChildren(HashSet<int> flagged, List<ProcLink> all,
                                                    int limit)
        {
            List<int> result = new List<int>();
            if (flagged == null || all == null || flagged.Count == 0 || limit <= 0) return result;
            HashSet<int> seen = new HashSet<int>(flagged);
            bool grew = true;
            while (grew && result.Count < limit)
            {
                grew = false;
                foreach (ProcLink p in all)
                {
                    if (p == null || p.Pid <= 0 || seen.Contains(p.Pid)) continue;
                    if (!seen.Contains(p.Parent)) continue;
                    seen.Add(p.Pid);
                    result.Add(p.Pid);
                    grew = true;
                    if (result.Count >= limit) break;
                }
            }
            return result;
        }

        // Tệp đã được cách ly trong ít phút gần đây nhưng nay lại có mặt. Nguồn
        // tái sinh (tiến trình/tác vụ/WMI) vẫn đang chạy; chỉ cách ly lại sẽ lặp.
        private static void ScanResurrected(List<PcItem> findings,
                                            Dictionary<string, int> reinfected)
        {
            if (reinfected == null || reinfected.Count == 0) return;
            HashSet<string> covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PcItem x in findings)
            {
                string p = Str(x, "path");
                if (p.Length > 0 && IsFileKind(x.Kind)) covered.Add(p);
            }
            // Gắn cảnh báo vào mục đã có, để không cách ly trùng một đường dẫn.
            foreach (PcItem x in findings)
            {
                string p = Str(x, "path");
                int count;
                if (p.Length == 0 || !reinfected.TryGetValue(p, out count)) continue;
                try { if (!File.Exists(p)) continue; } catch { continue; }
                x.High = true;
                string detail = x.Detail ?? "";
                if (detail.IndexOf("reinfected-payload", StringComparison.Ordinal) < 0)
                    x.Detail = detail + S.Pc.ReinfectedSuffix(count);
            }
            // Đường dẫn được ghi nhớ nhưng lần quét này không tạo mục nào (thư mục
            // ngoài phạm vi quét): vẫn báo để người dùng thấy nguồn tái sinh.
            foreach (KeyValuePair<string, int> kv in reinfected)
            {
                string p = kv.Key;
                if (p.Length == 0 || covered.Contains(p)) continue;
                try { if (!File.Exists(p)) continue; } catch { continue; }
                PcItem r = New(PcKind.ReinfectSource, true, ShieldGate.Detect.Leaf(p),
                               p + "  ->  reinfected-payload x" + kv.Value);
                r.Data["path"] = p;
                r.Data["root"] = ShieldGate.Detect.DirName(p);
                findings.Add(r);
                covered.Add(p);
            }
        }

        // Gốc các ổ cố định và ổ rời: cùng cấu trúc shortcut/thư mục giả như USB,
        // nên dùng lại bộ dò của UsbScan thay vì viết luật riêng.
        private static void ScanDriveRoots(List<PcItem> findings)
        {
            try
            {
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!d.IsReady) continue;
                        if (d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable) continue;
                        string root = d.RootDirectory.FullName;
                        UsbScanResult r = UsbScan.DetectRoot(root);
                        foreach (UsbItem it in r.Items)
                        {
                            if (it.Kind == UsbKind.FakeFolder)
                            {
                                // Tren o he thong, chi bao thu muc gia khi co bang chung
                                // manh (payload/clsid). Ten chi hoi giong thu muc that
                                // (vd "download") khong du de de xuat xoa ca cay thu muc.
                                if (!it.High) continue;
                                PcItem i = New(PcKind.DriveFakeFolder, it.High, it.FolderName,
                                               it.Path + "  ->  " + string.Join("; ", it.Codes.ToArray()));
                                i.Data["root"] = root;
                                i.Data["folder"] = it.FolderName;
                                // Gốc ổ bị USB vaccine khoá ghi nhưng thư mục con vẫn
                                // ghi được: vẫn cho sửa theo từng thư mục.
                                if (!DriveWritableForFix(root)
                                    && !Native.CanWrite(System.IO.Path.Combine(root, it.FolderName)))
                                    i.ManualReason = S.Pc.DriveLocked;
                                findings.Add(i);
                            }
                            else if (it.Kind == UsbKind.HiddenFolder)
                            {
                                PcItem i = New(PcKind.DriveHiddenFolder, true,
                                               S.Usb.NamelessLabel(UsbRestore.Display(it.FolderName)),
                                               it.Path);
                                i.Data["root"] = root;
                                i.Data["folder"] = it.FolderName;
                                MarkDriveManual(i, root);
                                findings.Add(i);
                            }
                            else if (it.Kind == UsbKind.Shortcut && it.High)
                            {
                                PcItem i = New(PcKind.DriveShortcut, true, ShieldGate.Detect.Leaf(it.Path),
                                               it.Path + "  ->  " + string.Join("; ", it.Codes.ToArray()));
                                i.Data["path"] = it.Path;
                                i.Data["root"] = root;
                                MarkDriveManual(i, root);
                                findings.Add(i);
                            }
                            else if (it.Kind == UsbKind.RootExe && it.High)
                            {
                                PcItem i = New(PcKind.DriveExe, true, ShieldGate.Detect.Leaf(it.Path),
                                               it.Path + "  ->  " + string.Join("; ", it.Codes.ToArray()));
                                i.Data["path"] = it.Path;
                                i.Data["root"] = root;
                                MarkDriveManual(i, root);
                                findings.Add(i);
                            }
                            else if (it.Kind == UsbKind.Other && it.Codes.Contains("root-marker"))
                            {
                                // inf.bin/Mtext.bin/ATTT.ico: bien the Docusment khong
                                // co open/shellexecute trong autorun.inf.
                                PcItem i = New(PcKind.DriveMarker, true,
                                               ShieldGate.Detect.Leaf(it.Path),
                                               it.Path + "  ->  " + string.Join("; ", it.Codes.ToArray()));
                                i.Data["path"] = it.Path;
                                i.Data["root"] = root;
                                MarkDriveManual(i, root);
                                findings.Add(i);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        // Shortcut nằm trong thư mục con của ổ rời, không chỉ ở gốc. Mẫu mới đặt
        // E:\DATA_MT4XZ7LS\DATA_MT4XZ7LS.lnk trỏ ra %TEMP%\1.exe nên quét gốc ổ
        // một mình sẽ bỏ sót. Giới hạn độ sâu để không quét cả ổ dung lượng lớn.
        private static void ScanDriveShortcuts(List<PcItem> findings)
        {
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (PcItem x in findings)
            {
                string p = Str(x, "path");
                if (p.Length > 0) seen.Add(p);
            }
            try
            {
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    try
                    {
                        if (!d.IsReady || d.DriveType != DriveType.Removable) continue;
                        string root = d.RootDirectory.FullName;
                        foreach (TreeItem t in Tree.Walk(root, null, 8000, 15, 3))
                        {
                            if (t.IsDir) continue;
                            if (!string.Equals(System.IO.Path.GetExtension(t.Name), ".lnk",
                                               StringComparison.OrdinalIgnoreCase)) continue;
                            if (!seen.Add(t.Path)) continue;
                            List<string> why;
                            if (!ShieldGate.Detect.LnkVerdict(t.Path, root, t.Attrs, out why))
                                continue;
                            PcItem i = New(PcKind.DriveShortcut, true, t.Name,
                                           t.Path + "  ->  " + string.Join("; ", why.ToArray()));
                            i.Data["path"] = t.Path;
                            i.Data["root"] = root;
                            MarkDriveManual(i, root);
                            findings.Add(i);
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        // Desktop / Documents / Downloads ...: virus tha shortcut va script tai day
        // de nguoi dung bam nham, hoac de tu chay lai sau khi khoi dong.
        private static void ScanUserFolders(List<PcItem> findings)
        {
            List<string> dirs = new List<string>();
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            AddDir(dirs, profile);
            AddDir(dirs, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            AddDir(dirs, Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            AddDir(dirs, Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
            AddDir(dirs, Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
            AddDir(dirs, Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
            if (profile.Length > 0) AddDir(dirs, System.IO.Path.Combine(profile, "Downloads"));
            string pub = Environment.GetEnvironmentVariable("PUBLIC");
            if (!string.IsNullOrEmpty(pub)) AddDir(dirs, System.IO.Path.Combine(pub, "Desktop"));

            foreach (string dir in dirs)
            {
                string[] files;
                try { files = Directory.GetFiles(dir); }
                catch { continue; }
                foreach (string path in files)
                {
                    try
                    {
                        string ext = ShieldGate.Detect.Ext(path);
                        if (ext != ".lnk" && !ShieldGate.Detect.ScriptExts.Contains(ext)) continue;
                        FileAttributes attrs = File.GetAttributes(path);
                        List<string> why;
                        bool bad = ext == ".lnk"
                            ? ShieldGate.Detect.LnkVerdict(path, dir, attrs, out why)
                            : ShieldGate.Detect.ScriptVerdict(path, attrs, 0, out why);
                        if (!bad) continue;
                        PcItem i = New(ext == ".lnk" ? PcKind.DriveShortcut : PcKind.DroppedFile,
                                       true, ShieldGate.Detect.Leaf(path),
                                       path + "  ->  " + string.Join("; ", why.ToArray()));
                        i.Data["path"] = path;
                        i.Data["root"] = dir;
                        findings.Add(i);
                    }
                    catch { }
                }
            }
        }

        private static void AddDir(List<string> dirs, string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            foreach (string e in dirs)
                if (string.Equals(e, dir, StringComparison.OrdinalIgnoreCase)) return;
            dirs.Add(dir);
        }

        // WMI permanent event subscription: cach virus chay lai moi khi cam USB
        // ma khong can tien trinh hay muc khoi dong nao.
        private static void ScanWmi(List<PcItem> findings)
        {
            string[] classes = { "CommandLineEventConsumer", "ActiveScriptEventConsumer" };
            ManagementScope scope = null;
            try
            {
                scope = new ManagementScope(@"\\.\root\subscription");
                scope.Connect();
            }
            catch { return; }

            foreach (string cls in classes)
            {
                try
                {
                    ManagementObjectSearcher s = new ManagementObjectSearcher(scope,
                        new ObjectQuery("SELECT * FROM " + cls));
                    s.Options.Timeout = TimeSpan.FromSeconds(10);
                    foreach (ManagementBaseObject o in s.Get())
                    {
                        ManagementObject mo = o as ManagementObject;
                        if (mo == null) continue;
                        try
                        {
                            string name = Convert.ToString(mo["Name"]);
                            string action = cls == "CommandLineEventConsumer"
                                ? (Convert.ToString(mo["ExecutablePath"]) + " " +
                                   Convert.ToString(mo["CommandLineTemplate"])).Trim()
                                : Convert.ToString(mo["ScriptText"]);
                            ShieldGate.CommandCheck v = ShieldGate.Detect.CommandVerdict(action);
                            bool high = cls == "ActiveScriptEventConsumer" || (v != null && v.High);
                            PcItem i = New(PcKind.WmiConsumer, high, name,
                                           cls + "  ->  " + Cut(action, 300));
                            i.Data["class"] = cls;
                            i.Data["name"] = name;
                            findings.Add(i);
                        }
                        catch { }
                        finally { try { mo.Dispose(); } catch { } }
                    }
                }
                catch { }
            }
        }

        // Virus doi chuong trinh mo tep .lnk de moi shortcut deu chay ma doc.
        private static void ScanLnkAssoc(List<PcItem> findings)
        {
            object val;
            RegistryValueKind kind;
            string ext = @"Software\Classes\.lnk";
            if (Reg.Read(RegistryHive.CurrentUser, ext, "", out val, out kind))
            {
                string prog = Convert.ToString(val);
                if (!string.IsNullOrEmpty(prog)
                    && !string.Equals(prog.Trim(), "lnkfile", StringComparison.OrdinalIgnoreCase))
                {
                    PcItem i = New(PcKind.LnkAssoc, true, ".lnk", ext + "  ->  " + prog);
                    i.Data["hive"] = RegistryHive.CurrentUser;
                    i.Data["path"] = ext;
                    i.Data["name"] = "";
                    findings.Add(i);
                }
            }

            string uc = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.lnk\UserChoice";
            if (Reg.Read(RegistryHive.CurrentUser, uc, "ProgId", out val, out kind))
            {
                string prog = Convert.ToString(val);
                if (!string.IsNullOrEmpty(prog)
                    && !string.Equals(prog.Trim(), "lnkfile", StringComparison.OrdinalIgnoreCase))
                {
                    PcItem i = New(PcKind.LnkAssoc, true, ".lnk", uc + "  ->  " + prog);
                    i.Data["hive"] = RegistryHive.CurrentUser;
                    i.Data["path"] = uc;
                    i.Data["name"] = "ProgId";
                    findings.Add(i);
                }
            }
        }

        // Registry: các khoá File Explorer bị hỏng hoặc bị ghi đè. Mỗi mục là một
        // lựa chọn riêng trong danh sách kết quả, người dùng tự quyết định sửa.
        private static void ScanRegistry(List<PcItem> findings)
        {
            // Ghi ảnh chụp cờ xem tệp ở lần quét đầu, rồi chỉ báo khi giá trị đổi.
            // Chạy dưới SYSTEM thì RegViewGuard tự bỏ qua vì HKCU ở đó là của SYSTEM.
            RegViewGuard.EnsureBaseline();
            foreach (RegIssue issue in RegistryGuard.Detect(true))
            {
                PcItem i = New(PcKind.RegHealth, issue.High, issue.Title,
                               RegistryGuard.Detail(issue));
                i.Data["hive"] = issue.Hive;
                i.Data["path"] = issue.Path;
                i.Data["name"] = issue.Name;
                i.Data["value"] = issue.Expected;
                i.Data["kind"] = issue.Kind;
                i.Data["delete"] = issue.Remove;
                findings.Add(i);
            }
        }

        private static string Cut(string s, int n)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return s.Length > n ? s.Substring(0, n) + "…" : s;
        }


        private static void ScanStartupDir(string folder, List<PcItem> findings)
        {
            try
            {
                foreach (string path in Directory.GetFileSystemEntries(folder))
                {
                    try { if (Directory.Exists(path)) continue; }
                    catch { continue; }
                    string ext = ShieldGate.Detect.Ext(path);
                    bool isExe = ext == ".exe" || ext == ".scr" || ext == ".com" || ext == ".pif";
                    if (!ShieldGate.Detect.ScriptExts.Contains(ext) && ext != ".lnk" && !isExe) continue;
                    FileAttributes attrs = File.GetAttributes(path);
                    List<string> why;
                    bool bad;
                    if (isExe)
                    {
                        // Thư mục Startup hầu như chỉ có shortcut; tệp chạy thật ở
                        // đây là bất thường. Bỏ qua tệp có chữ ký hợp lệ.
                        bad = !ShieldGate.Detect.IsSigned(path);
                        why = new List<string>();
                        if (bad) why.Add("unsigned-startup-exe");
                    }
                    else
                    {
                        bad = ext == ".lnk"
                            ? ShieldGate.Detect.LnkVerdict(path, folder, attrs, out why)
                            : ShieldGate.Detect.ScriptVerdict(path, attrs, 0, out why);
                    }
                    if (!bad) continue;
                    PcItem i = New(PcKind.StartupFile, true, ShieldGate.Detect.Leaf(path),
                                   string.Join("; ", why.ToArray()) + "  ->  " + path);
                    i.Data["path"] = path;
                    i.Data["root"] = folder;
                    findings.Add(i);
                }
            }
            catch { }
        }

        private static void ScanTasks(List<PcItem> findings)
        {
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string tasksDir = System.IO.Path.Combine(win, @"System32\Tasks");
            if (Environment.Is64BitOperatingSystem && !Environment.Is64BitProcess)
            {
                string sysnative = System.IO.Path.Combine(win, @"Sysnative\Tasks");
                if (Directory.Exists(sysnative)) tasksDir = sysnative;
            }
            if (!Directory.Exists(tasksDir)) return;
            WalkTasks(tasksDir, tasksDir, findings, 0);
        }

        private static void WalkTasks(string tasksRoot, string dir, List<PcItem> findings, int depth)
        {
            if (depth > 8) return;
            string[] entries;
            try { entries = Directory.GetFileSystemEntries(dir); }
            catch { return; }
            foreach (string path in entries)
            {
                try
                {
                    if (Directory.Exists(path))
                    {
                        WalkTasks(tasksRoot, path, findings, depth + 1);
                        continue;
                    }
                    string rel = path.Substring(tasksRoot.Length).TrimStart('\\');
                    // Task Scheduler an cac tac vu trong \Microsoft\... va tac vu Hidden
                    // theo mac dinh, nen nguoi dung tim khong thay. Van quet, nhung chi
                    // bao khi lenh tro vao thu muc nguoi dung ghi duoc hoac script host.
                    bool microsoft = rel.StartsWith("Microsoft\\", StringComparison.OrdinalIgnoreCase);
                    XmlDocument doc = new XmlDocument();
                    doc.XmlResolver = null;
                    doc.Load(path);
                    string action;
                    if (!TaskSuspicious(doc, microsoft, out action)) continue;
                    string name = System.IO.Path.GetFileName(rel);
                    string tpath = "\\" + System.IO.Path.GetDirectoryName(rel);
                    string detail = "\\" + rel + "  ->  " + action;
                    if (TaskHidden(doc)) detail += "  [hidden]";
                    PcItem i = New(PcKind.Task, true, name, detail);
                    i.Data["name"] = name;
                    i.Data["path"] = tpath;
                    findings.Add(i);
                }
                catch { }
            }
        }

        // Tác vụ đã bị tắt thì không báo lại. Trước đây mỗi lần "Kiểm tra máy" lại
        // hiện đúng tác vụ vừa tắt và ghi "Đã sửa" thêm lần nữa, nên người dùng
        // tưởng virus tạo lại tác vụ.
        internal static bool TaskSuspicious(XmlDocument doc, out string action)
        {
            return TaskSuspicious(doc, false, out action);
        }

        // microsoftFolder: tac vu nam duoi \Microsoft\... Legit Windows tasks sometimes
        // use encoded PowerShell, so require a user-writable path or script host too.
        internal static bool TaskSuspicious(XmlDocument doc, bool microsoftFolder, out string action)
        {
            action = "";
            if (doc == null) return false;
            bool enabled = true;
            XmlNodeList en = doc.GetElementsByTagName("Enabled");
            if (en.Count > 0)
                enabled = !string.Equals(en[0].InnerText.Trim(), "false",
                                         StringComparison.OrdinalIgnoreCase);
            if (!enabled) return false;
            XmlNodeList cmds = doc.GetElementsByTagName("Command");
            XmlNodeList argsList = doc.GetElementsByTagName("Arguments");
            foreach (XmlNode n in cmds) action += n.InnerText + " ";
            foreach (XmlNode n in argsList) action += n.InnerText + " ";
            action = Environment.ExpandEnvironmentVariables(action).Trim();
            if (action.Length == 0) return false;
            ShieldGate.CommandCheck v = ShieldGate.Detect.CommandVerdict(action);
            if (v == null || !v.High) return false;
            return !microsoftFolder || TaskLooksUserControlled(action);
        }

        private static bool TaskLooksUserControlled(string action)
        {
            return Regex.IsMatch(action,
                       @"(?i)\\(appdata|temp|programdata|users\\public|downloads|desktop|documents)\\")
                || Regex.IsMatch(action, @"(?i)\b(mshta|wscript|cscript)(\.exe)?\b")
                || Regex.IsMatch(action, @"(?i)\.(vbs|vbe|js|jse|wsf|hta)\b")
                || Regex.IsMatch(action, @"(?i)(^|\\)\d{1,3}\.(exe|scr|com|pif)\b")
                || Regex.IsMatch(action, @"(?i)\battrib\s+[+\-][hsrc]");
        }

        private static bool TaskHidden(XmlDocument doc)
        {
            XmlNodeList n = doc.GetElementsByTagName("Hidden");
            return n.Count > 0
                && string.Equals(n[0].InnerText.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        }

        // ----------------------------------------------------------------- sửa

        internal static bool BackupReg(RegistryHive hive, string path, out string error)
        {
            string file;
            return BackupReg(hive, path, out error, out file);
        }

        // Sao lưu một khoá trước khi sửa. Chỉ trả true khi reg.exe thoát 0 **và**
        // tệp .reg có thật: exit code 0 mà không có tệp cũng không phải bản sao.
        // Bên gọi phải dừng khi hàm này trả false, để không xoá mà không có đường lùi.
        internal static bool BackupReg(RegistryHive hive, string path, out string error, out string file)
        {
            error = "";
            file = "";
            string full = (hive == RegistryHive.LocalMachine ? "HKEY_LOCAL_MACHINE\\" : "HKEY_CURRENT_USER\\") + path;
            try
            {
                Paths.EnsureDirs();
                string safe = Regex.Replace(full, @"[\\/:*?""<>|]", "_");
                string dest = System.IO.Path.Combine(Paths.BakDir,
                    "reg_" + safe + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".reg");
                string output;
                int code = Native.Run(Native.SysExe("reg.exe"),
                    "export \"" + full + "\" \"" + dest + "\" /y", 20000, out output);
                bool written = false;
                try { written = File.Exists(dest) && new FileInfo(dest).Length > 0; }
                catch { }
                if (code == 0 && written)
                {
                    file = dest;
                    return true;
                }
                error = S.Err.RegBackup(full);
                Log.Write(S.Log.RegBackupFailed(full, code), "WARN");
            }
            catch (Exception e)
            {
                error = S.Err.RegBackup(full);
                Log.Write(S.Log.RegBackupFailed(full, -1) + " " + e.Message, "WARN");
            }
            return false;
        }

        // Thư mục dùng chung (Temp, Downloads, Desktop, ProgramData...): chỉ dừng
        // đúng tiến trình payload, không dừng cả thư mục vì có thể có ứng dụng
        // hợp lệ của người dùng đang chạy.
        private static bool IsSharedDropRoot(string dir)
        {
            try
            {
                string d = (dir ?? "").TrimEnd('\\');
                if (d.Length == 0) return true;
                foreach (string x in ShieldGate.Detect.DropDirs())
                {
                    if (string.Equals((x ?? "").TrimEnd('\\'), d,
                                      StringComparison.OrdinalIgnoreCase)) return true;
                }
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                foreach (string sub in new string[] { "Downloads", "Desktop", "Documents" })
                {
                    if (string.Equals(System.IO.Path.Combine(profile, sub), d,
                                      StringComparison.OrdinalIgnoreCase)) return true;
                }
                string winTemp = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
                return string.Equals(winTemp, d, StringComparison.OrdinalIgnoreCase);
            }
            catch { return true; }
        }

        // Dừng nguồn đang chạy từ thư mục của tệp payload/tái sinh: ảnh trùng
        // đúng tệp, và (nếu không phải thư mục dùng chung) mọi ảnh trong thư mục.
        private static void StopSourceOf(PcItem f)
        {
            string p = Str(f, "path");
            if (p.Length > 0) UsbScan.StopImage(p);
            string dir = Str(f, "root");
            if (dir.Length == 0 && p.Length > 0)
                dir = ShieldGate.Detect.DirName(p);
            if (dir.Length > 0 && !IsSharedDropRoot(dir)) UsbScan.StopProcesses(dir);
        }

        // Dừng tiến trình vẫn chạy từ ảnh vừa cách ly, kể cả bản sao cùng thư mục
        // mang tên ngẫu nhiên. Chỉ gọi sau khi đã cách ly nên danh sách ảnh đều
        // là mẫu; không dừng cả thư mục dùng chung. Trả về số tiến trình đã dừng.
        private static int StopQuarantinedImages(List<string> paths)
        {
            HashSet<string> exact = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string p in paths)
            {
                if (string.IsNullOrEmpty(p)) continue;
                exact.Add(p);
                string d = ShieldGate.Detect.DirName(p);
                if (d.Length > 0) dirs.Add(d.TrimEnd('\\'));
            }
            if (exact.Count == 0) return 0;

            int killed = 0;
            int self = Process.GetCurrentProcess().Id;
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            try
            {
                ManagementScope scope = new ManagementScope(@"\\.\root\cimv2");
                scope.Connect();
                ManagementObjectSearcher s = new ManagementObjectSearcher(scope, new ObjectQuery(
                    "SELECT ProcessId, Name, ExecutablePath FROM Win32_Process"));
                s.Options.Timeout = TimeSpan.FromSeconds(10);
                foreach (ManagementBaseObject o in s.Get())
                {
                    ManagementObject mo = o as ManagementObject;
                    if (mo == null) continue;
                    try
                    {
                        int pid = Convert.ToInt32(mo["ProcessId"]);
                        if (pid == self) continue;
                        string path = Convert.ToString(mo["ExecutablePath"]) ?? "";
                        if (path.Length == 0) continue;
                        if (win.Length > 0
                            && path.StartsWith(win + "\\", StringComparison.OrdinalIgnoreCase))
                            continue;
                        bool hit = exact.Contains(path);
                        if (!hit)
                        {
                            string d = ShieldGate.Detect.DirName(path);
                            hit = d.Length > 0 && dirs.Contains(d.TrimEnd('\\'))
                                  && ShieldGate.Detect.IsRandomName(path);
                        }
                        if (!hit) continue;
                        try
                        {
                            using (Process p = Process.GetProcessById(pid)) p.Kill();
                            killed++;
                        }
                        catch { }
                    }
                    catch { }
                    finally { try { mo.Dispose(); } catch { } }
                }
            }
            catch { }
            return killed;
        }

        public static void Fix(IList<PcItem> items, Action<PcItem, bool, string> done, Func<bool> cancelled,
                               out int okCount, out int failCount)
        {
            okCount = 0;
            failCount = 0;
            string batch = Quarantine.NewBatch("pc", "");
            // Tệp đã cách ly được ghi nhớ để lần quét sau biết virus tạo lại.
            List<string> quarantined = new List<string>();
            // Dừng tiến trình trước, rồi mới xoá cơ chế khởi động và tệp. Nếu xoá
            // tác vụ trước, tiến trình đang chạy sẽ tạo lại ngay trong cùng lượt.
            List<PcItem> ordered = new List<PcItem>();
            // Cùng một đường dẫn có thể xuất hiện ở nhiều mục (payload, tiến trình,
            // mục bị tạo lại). Chỉ cách ly một lần, tránh mục thứ hai báo lỗi.
            HashSet<string> seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int pass = 0; pass < 4; pass++)
                foreach (PcItem f in items)
                {
                    if (!f.Fixable || FixPass(f.Kind) != pass) continue;
                    string p = Str(f, "path");
                    if (IsFileKind(f.Kind) && p.Length > 0 && !seenFiles.Add(p)) continue;
                    ordered.Add(f);
                }
            // Ổ có thể đang bị chính ShieldGate khoá ghi: tạm mở đúng lúc sửa
            // rồi bật lại trong finally, giống luồng quét USB.
            bool paused = NeedsWritePause(ordered) && Policy.BeginCleanPause();
            try
            {
                foreach (PcItem f in ordered)
                {
                    if (cancelled != null && cancelled()) break;
                    bool ok = false;
                    string err = "";
                    try
                    {
                        RegistryHive hive = f.Data.ContainsKey("hive")
                            ? (RegistryHive)f.Data["hive"] : RegistryHive.LocalMachine;
                        switch (f.Kind)
                        {
                            case PcKind.RunValue:
                                // Không có bản sao khoá thì không xoá giá trị.
                                if (!BackupReg(hive, Str(f, "path"), out err)) break;
                                ok = Reg.DeleteValue(hive, Str(f, "path"), Str(f, "name"));
                                break;
                            case PcKind.WinlogonShell:
                            case PcKind.WinlogonUserinit:
                            case PcKind.AppInit:
                                if (!BackupReg(hive, Str(f, "path"), out err)) break;
                                ok = Reg.Write(hive, Str(f, "path"), Str(f, "name"), f.Data["value"],
                                               f.Data.ContainsKey("kind")
                                                   ? (RegistryValueKind)f.Data["kind"] : RegistryValueKind.String);
                                break;
                            case PcKind.MountPoint:
                                if (!BackupReg(hive, Str(f, "path"), out err)) break;
                                ok = Reg.DeleteTree(hive, Str(f, "path"));
                                break;
                            case PcKind.StartupFile:
                                ok = Quarantine.Add(Str(f, "path"), Str(f, "root"), batch, "startup", out err);
                                if (ok) quarantined.Add(Str(f, "path"));
                                break;
                            case PcKind.Task:
                                ok = RemoveTask(Str(f, "path"), Str(f, "name"), out err);
                                break;
                            case PcKind.Service:
                                ok = RemoveService(Str(f, "name"), out err);
                                break;
                            case PcKind.DroppedFile:
                                StopSourceOf(f);
                                ok = Quarantine.Add(Str(f, "path"), Str(f, "root"), batch, "dropped", out err);
                                if (ok) quarantined.Add(Str(f, "path"));
                                break;
                            case PcKind.ReinfectSource:
                                // Tệp xuất hiện lại sau cách ly: dừng tiến trình trong
                                // thư mục nguồn trước, nếu không nó ghi lại ngay.
                                StopSourceOf(f);
                                ok = Quarantine.Add(Str(f, "path"), Str(f, "root"), batch,
                                                    "resurrected", out err);
                                if (ok) quarantined.Add(Str(f, "path"));
                                break;
                            case PcKind.DriveMarker:
                                if (!Native.CanWrite(Str(f, "root")))
                                {
                                    err = S.Err.DriveReadOnly(Str(f, "root"));
                                    break;
                                }
                                ok = Quarantine.Add(Str(f, "path"), Str(f, "root"), batch,
                                                    "drive-marker", out err);
                                break;
                            case PcKind.DriveShortcut:
                            case PcKind.DriveExe:
                                // Ổ chỉ đọc: không thử từng tệp để khỏi ghi hàng loạt lỗi.
                                if (!Native.CanWrite(Str(f, "root")))
                                    err = S.Err.DriveReadOnly(Str(f, "root"));
                                else
                                {
                                    // Tệp chạy trên ổ có thể đang chạy và giữ file.
                                    UsbScan.StopImage(Str(f, "path"));
                                    ok = Quarantine.Add(Str(f, "path"), Str(f, "root"), batch, "drive", out err);
                                }
                                break;
                            case PcKind.DriveFakeFolder:
                                string folder = Str(f, "folder");
                                string droot = Str(f, "root");
                                string folderPath = System.IO.Path.Combine(droot, folder);
                                // Dropper trong thư mục giả (1.exe) phải dừng trước.
                                UsbScan.StopProcesses(folderPath);
                                // Gốc ổ khoá ghi (USB vaccine) nhưng thư mục con vẫn ghi
                                // được: vẫn cách ly theo thư mục. Nơi thật sự chỉ đọc
                                // thì sao chép mẫu vào kho, giữ bản gốc cho người dùng.
                                bool rootWritable = Native.CanWrite(droot);
                                bool folderWritable = Native.CanWrite(folderPath);
                                if (!rootWritable && !folderWritable)
                                {
                                    err = S.Err.DriveReadOnly(droot);
                                    break;
                                }
                                bool copyOnly = !folderWritable;
                                int innerFail = 0;
                                int innerKept = 0;
                                int innerDone = UsbScan.QuarantineTree(folderPath, droot, batch,
                                                                       ref innerFail, ref innerKept,
                                                                       copyOnly);
                                if (!copyOnly && innerKept == 0)
                                    UsbRestore.RemoveWrapper(droot, folder);
                                ok = innerFail == 0;
                                if (copyOnly && innerDone > 0)
                                    Log.Write(S.Log.ReadOnlyCopied(innerDone, droot), "WARN");
                                if (innerKept > 0) Log.Write(S.Log.FakeFolderKept(innerKept, droot), "INFO");
                                if (innerFail > 0) err = S.Err.Unknown;
                                break;
                            case PcKind.DriveHiddenFolder:
                                RestoreResult rr = UsbRestore.Restore(Str(f, "root"),
                                    new List<string> { Str(f, "folder") }, null);
                                ok = rr.DirsLeft == 0;
                                if (rr.NoWrite) err = S.Err.DriveReadOnly(Str(f, "root"));
                                else if (!ok) err = S.Err.Unknown;
                                break;
                            case PcKind.WmiConsumer:
                                ok = DeleteWmiConsumer(Str(f, "class"), Str(f, "name"));
                                break;
                            case PcKind.LnkAssoc:
                                if (!BackupReg(hive, Str(f, "path"), out err)) break;
                                ok = Reg.DeleteValue(hive, Str(f, "path"), Str(f, "name"));
                                if (!ok) ok = Reg.DeleteTree(hive, Str(f, "path"));
                                break;
                            case PcKind.RegHealth:
                                if (!BackupReg(hive, Str(f, "path"), out err)) break;
                                if (f.Data.ContainsKey("delete") && Convert.ToBoolean(f.Data["delete"]))
                                    ok = Reg.DeleteValue(hive, Str(f, "path"), Str(f, "name"));
                                else
                                    ok = Reg.Write(hive, Str(f, "path"), Str(f, "name"),
                                                   f.Data["value"],
                                                   f.Data.ContainsKey("kind")
                                                       ? (RegistryValueKind)f.Data["kind"]
                                                       : RegistryValueKind.String);
                                break;
                            case PcKind.Process:
                            case PcKind.FakeProcess:
                            case PcKind.SideloadProcess:
                                ok = StopOne(f, out err);
                                break;
                        }
                    }
                    catch (Exception e) { ok = false; err = e.Message; }

                    // Tệp đã biến mất (bảo vệ nền vừa xử lý) không phải lỗi cần báo.
                    if (!ok && err.Length == 0
                        && (f.Kind == PcKind.StartupFile || f.Kind == PcKind.DroppedFile
                            || f.Kind == PcKind.ReinfectSource || f.Kind == PcKind.DriveMarker
                            || f.Kind == PcKind.DriveShortcut || f.Kind == PcKind.DriveExe))
                        ok = true;

                    if (ok) { okCount++; Log.Write(S.Log.PcFixed(f.Kind.ToString(), f.Arg1), "WARN"); }
                    else failCount++;
                    if (done != null) done(f, ok, err);
                }

                // Tệp vừa cách ly đã được nguồn ghi lại ngay trong cùng lượt:
                // dừng tiến trình trong thư mục nguồn rồi cách ly lại một lần.
                // Không lặp vô hạn; lần quét sau vẫn báo nếu còn nguồn khác.
                List<string> reborn = new List<string>();
                foreach (string p in quarantined)
                {
                    try { if (File.Exists(p)) reborn.Add(p); } catch { }
                }
                foreach (string p in reborn)
                {
                    string dir = ShieldGate.Detect.DirName(p);
                    UsbScan.StopImage(p);
                    if (dir.Length > 0 && !IsSharedDropRoot(dir)) UsbScan.StopProcesses(dir);
                    string again;
                    if (Quarantine.Add(p, dir, batch, "resurrected", out again))
                        Log.Write(S.Log.PcReinfected(p), "WARN");
                }

                // Cặp tiến trình canh nhau: ảnh đã rời đĩa nhưng bản sao còn trong
                // bộ nhớ vẫn bật lại. Mẫu 12/2026 để spoolsv.exe giả trong %APPDATA%
                // và tiến trình con "bZBADQW@D[NB^]NEK>A^"; giết một bản thì bản
                // kia dựng lại, nên phải dừng cả hai ngay trong lượt sửa.
                if (quarantined.Count > 0)
                {
                    for (int round = 0; round < 3; round++)
                    {
                        if (cancelled != null && cancelled()) break;
                        int rebornKilled = StopQuarantinedImages(quarantined);
                        if (rebornKilled == 0) break;
                        Log.Write(S.Log.ProcessReborn(rebornKilled), "WARN");
                        foreach (string p in quarantined)
                        {
                            try { if (!File.Exists(p)) continue; }
                            catch { continue; }
                            string again;
                            Quarantine.Add(p, ShieldGate.Detect.DirName(p),
                                           batch, "resurrected", out again);
                        }
                    }
                }
            }
            finally
            {
                if (paused) Policy.EndCleanPause();
            }
            try { Settings.SetPcFixEvent(okCount, failCount); }
            catch { }
            // Ghi nhớ sau khi sửa xong, một lần cho cả lượt (không ghi settings
            // cho từng tệp). Lần quét sau thấy lại cùng đường dẫn sẽ cảnh báo.
            if (quarantined.Count > 0)
            {
                try { Settings.NotePcQuarantineMany(quarantined); }
                catch { }
            }
        }

        // Thứ tự sửa: 0 tiến trình/dịch vụ, 1 tác vụ/WMI, 2 startup/registry,
        // 3 tệp. Tách hàm để self-test kiểm được mà không cần chạy schtasks.
        // Mục thao tác trên một tệp cụ thể: dùng để chống trùng theo đường dẫn.
        private static bool IsFileKind(PcKind kind)
        {
            switch (kind)
            {
                case PcKind.StartupFile:
                case PcKind.DroppedFile:
                case PcKind.ReinfectSource:
                case PcKind.DriveMarker:
                case PcKind.DriveShortcut:
                case PcKind.DriveExe:
                    return true;
                default:
                    return false;
            }
        }

        internal static int FixPass(PcKind kind)
        {
            switch (kind)
            {
                case PcKind.Process:
                case PcKind.FakeProcess:
                case PcKind.SideloadProcess:
                case PcKind.Service: return 0;
                case PcKind.Task:
                case PcKind.WmiConsumer: return 1;
                case PcKind.RunValue:
                case PcKind.WinlogonShell:
                case PcKind.WinlogonUserinit:
                case PcKind.AppInit:
                case PcKind.StartupFile:
                case PcKind.LnkAssoc:
                case PcKind.MountPoint: return 2;
                default: return 3;
            }
        }

        // Chỉ dừng đúng tiến trình đã quét: PID có thể bị hệ thống cấp lại cho
        // tiến trình khác giữa lúc quét và lúc sửa. Tên luôn kiểm được; đường dẫn
        // chỉ kiểm được khi tiến trình cùng kiến trúc (x86 đọc x64 sẽ ném lỗi).
        private static bool StopOne(PcItem f, out string error)
        {
            error = "";
            int pid;
            if (!f.Data.ContainsKey("pid")
                || !int.TryParse(Convert.ToString(f.Data["pid"]), out pid) || pid <= 0)
            {
                error = S.Err.Unknown;
                return false;
            }
            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    string name = f.Arg1 ?? "";
                    // ProcessName có thể ném lỗi với tên chứa ký tự NTFS như ">";
                    // khi đó phần kiểm tra ảnh bên dưới vẫn đủ chắc.
                    bool sameName = true;
                    try
                    {
                        sameName = string.Equals(p.ProcessName + ".exe", name,
                                                 StringComparison.OrdinalIgnoreCase)
                                || string.Equals(p.ProcessName, name,
                                                 StringComparison.OrdinalIgnoreCase);
                    }
                    catch { }
                    if (name.Length > 0 && !sameName)
                    {
                        error = S.Err.ProcessChanged(name);
                        return false;
                    }
                    string expected = Str(f, "path");
                    if (expected.Length > 0)
                    {
                        string actual = Native.ProcessImagePath(pid);
                        if (actual.Length > 0
                            && !ShieldGate.Detect.SamePath(actual, expected))
                        {
                            error = S.Err.ProcessChanged(name);
                            return false;
                        }
                    }
                    p.Kill();
                }
                return true;
            }
            catch (ArgumentException)
            {
                // Tiến trình đã tự thoát: không phải lỗi.
                return true;
            }
            catch (Exception e) { error = e.Message; return false; }
        }

        // Sao lưu XML rồi xoá hẳn tác vụ. Chỉ tắt (/DISABLE) thì tiến trình đang
        // chạy bật lại được và tác vụ vẫn nằm đó chờ người dùng bấm nhầm.
        // Không sao lưu được thì lùi về tắt, để vẫn còn đường lùi.
        internal static bool RemoveTask(string folder, string name, out string error)
        {
            error = "";
            string tn = (folder ?? "").TrimEnd('\\') + "\\" + (name ?? "");
            string output;
            string backup;
            if (BackupTask(tn, out backup, out output))
            {
                if (Native.Run(Native.SysExe("schtasks.exe"),
                               "/Delete /TN \"" + tn + "\" /F", 20000, out output) == 0)
                {
                    Log.Write(S.Log.TaskDeleted(tn), "WARN");
                    return true;
                }
                error = output;
                return false;
            }
            bool ok = Native.Run(Native.SysExe("schtasks.exe"),
                                 "/Change /TN \"" + tn + "\" /DISABLE", 20000, out output) == 0;
            if (!ok) error = output;
            else Log.Write(S.Log.TaskDisabled(tn), "WARN");
            return ok;
        }

        // Sao lưu khoá dịch vụ rồi dừng và xoá. Chỉ xoá khi đã có bản sao .reg;
        // dịch vụ đang chạy sẽ chặn xoá tệp nên phải dừng trước (FixPass 0).
        internal static bool RemoveService(string name, out string error)
        {
            error = "";
            if (string.IsNullOrEmpty(name)) { error = S.Err.Unknown; return false; }
            string key = @"SYSTEM\CurrentControlSet\Services\" + name;
            if (!BackupReg(RegistryHive.LocalMachine, key, out error)) return false;

            string output;
            Native.Run(Native.SysExe("sc.exe"), "stop \"" + name + "\"", 20000, out output);
            int code = Native.Run(Native.SysExe("sc.exe"), "delete \"" + name + "\"",
                                  20000, out output);
            if (code == 0)
            {
                Log.Write(S.Log.ServiceDeleted(name), "WARN");
                return true;
            }
            error = output;
            return false;
        }

        private static bool BackupTask(string taskName, out string file, out string error)
        {
            file = "";
            error = "";
            try
            {
                Paths.EnsureDirs();
                string xml;
                int code = Native.Run(Native.SysExe("schtasks.exe"),
                    "/Query /TN \"" + taskName + "\" /XML", 20000, out xml);
                if (code != 0 || string.IsNullOrEmpty(xml)
                    || xml.IndexOf("<Task", StringComparison.OrdinalIgnoreCase) < 0
                    || xml.Length > 1024 * 1024)
                    return false;
                string safe = Regex.Replace(taskName.Trim('\\'), @"[\\/:*?""<>|]", "_");
                string dest = System.IO.Path.Combine(Paths.BakDir,
                    "task_" + safe + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".xml");
                File.WriteAllText(dest, xml, new System.Text.UTF8Encoding(false));
                if (!File.Exists(dest) || new FileInfo(dest).Length == 0) return false;
                file = dest;
                return true;
            }
            catch (Exception e) { error = e.Message; return false; }
        }

        // Ghi từng mục ra nhật ký. Trước đây chỉ có "N mục đáng ngờ" nên nhật ký
        // gửi đi không cho biết tiến trình/tác vụ nào, không chẩn đoán được.
        public static void LogFindings(IList<PcItem> items)
        {
            if (items == null) return;
            foreach (PcItem i in items)
                Log.Write(S.Log.PcItem(i.Kind.ToString(), i.Arg1, Cut(i.Detail, 300)), "INFO");
        }

        private static string Str(PcItem f, string key)
        {
            return f.Data.ContainsKey(key) ? Convert.ToString(f.Data[key]) : "";
        }

        // Xoá một WMI consumer cùng các binding trỏ tới nó. Đây là cách virus
        // chạy lại theo sự kiện (cắm USB, đăng nhập) mà không cần tệp khởi động.
        private static bool DeleteWmiConsumer(string cls, string name)
        {
            if (string.IsNullOrEmpty(cls) || string.IsNullOrEmpty(name)) return false;
            try
            {
                ManagementScope scope = new ManagementScope(@"\\.\root\subscription");
                scope.Connect();

                ManagementObjectSearcher bs = new ManagementObjectSearcher(scope,
                    new ObjectQuery("SELECT * FROM __FilterToConsumerBinding"));
                bs.Options.Timeout = TimeSpan.FromSeconds(10);
                foreach (ManagementBaseObject o in bs.Get())
                {
                    ManagementObject mo = o as ManagementObject;
                    if (mo == null) continue;
                    try
                    {
                        string consumer = Convert.ToString(mo["Consumer"]);
                        if (!string.IsNullOrEmpty(consumer)
                            && consumer.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0
                            && consumer.IndexOf(cls, StringComparison.OrdinalIgnoreCase) >= 0)
                            mo.Delete();
                    }
                    catch { }
                    finally { try { mo.Dispose(); } catch { } }
                }

                string safe = name.Replace("'", "\\'");
                ManagementObjectSearcher s = new ManagementObjectSearcher(scope,
                    new ObjectQuery("SELECT * FROM " + cls + " WHERE Name='" + safe + "'"));
                s.Options.Timeout = TimeSpan.FromSeconds(10);
                bool ok = false;
                foreach (ManagementBaseObject o in s.Get())
                {
                    ManagementObject mo = o as ManagementObject;
                    if (mo == null) continue;
                    try { mo.Delete(); ok = true; }
                    catch { }
                    finally { try { mo.Dispose(); } catch { } }
                }
                return ok;
            }
            catch { return false; }
        }
    }

    // ------------------------------------------------------------------ registry

    internal static class Reg
    {
        public static RegistryKey Base(RegistryHive hive)
        {
            return RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        }

        public static bool KeyExists(RegistryHive hive, string path)
        {
            try
            {
                using (RegistryKey k = Base(hive).OpenSubKey(path, false))
                    return k != null;
            }
            catch { return false; }
        }

        public static bool Read(RegistryHive hive, string path, string name,
                                out object value, out RegistryValueKind kind)
        {
            value = null;
            kind = RegistryValueKind.Unknown;
            try
            {
                using (RegistryKey k = Base(hive).OpenSubKey(path, false))
                {
                    if (k == null) return false;
                    object v = k.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (v == null) return false;
                    kind = k.GetValueKind(name);
                    value = v;
                    return true;
                }
            }
            catch { return false; }
        }

        public static bool Write(RegistryHive hive, string path, string name,
                                 object value, RegistryValueKind kind)
        {
            try
            {
                using (RegistryKey k = Base(hive).CreateSubKey(path))
                    k.SetValue(name, value, kind);
                return true;
            }
            catch { return false; }
        }

        public static bool DeleteValue(RegistryHive hive, string path, string name)
        {
            try
            {
                using (RegistryKey k = Base(hive).OpenSubKey(path, true))
                {
                    // Khóa chưa từng tồn tại thì coi như đã xóa xong: nếu trả về false
                    // thì mọi lần "tắt bảo vệ" đều bị báo lỗi, dù chẳng có gì để xóa.
                    if (k == null) return true;
                    k.DeleteValue(name, false);
                }
                return true;
            }
            catch { return false; }
        }

        public static bool DeleteTree(RegistryHive hive, string path)
        {
            try
            {
                using (RegistryKey k = Base(hive).OpenSubKey(path, false))
                {
                    if (k == null) return true;
                }
                Base(hive).DeleteSubKeyTree(path, false);
                return true;
            }
            catch { return false; }
        }

        public static List<string> SubKeys(RegistryHive hive, string path)
        {
            List<string> list = new List<string>();
            try
            {
                using (RegistryKey k = Base(hive).OpenSubKey(path, false))
                {
                    if (k == null) return list;
                    list.AddRange(k.GetSubKeyNames());
                }
            }
            catch { }
            return list;
        }

        public static List<KeyValuePair<string, object>> Values(RegistryHive hive, string path)
        {
            List<KeyValuePair<string, object>> list = new List<KeyValuePair<string, object>>();
            try
            {
                using (RegistryKey k = Base(hive).OpenSubKey(path, false))
                {
                    if (k == null) return list;
                    foreach (string name in k.GetValueNames())
                    {
                        object v = null;
                        try { v = k.GetValue(name); }
                        catch { }
                        list.Add(new KeyValuePair<string, object>(name, v));
                    }
                }
            }
            catch { }
            return list;
        }
    }
}
