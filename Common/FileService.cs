using System;
using System.Collections.Generic;
using System.IO;

namespace RemoteTool.Common
{
    // File-system browsing and transfer helpers.
    internal class FileService
    {
        public List<object> List(string path)
        {
            var result = new List<object>();
            if (string.IsNullOrEmpty(path) || path == "/" || path == "\\")
            {
                foreach (DriveInfo d in DriveInfo.GetDrives())
                {
                    if (!d.IsReady) continue;
                    result.Add(new
                    {
                        name = d.Name,
                        isDir = true,
                        size = (long)0,
                        modified = "",
                        drive = true,
                        free = d.AvailableFreeSpace,
                        total = d.TotalSize
                    });
                }
                return result;
            }

            var dir = new DirectoryInfo(path);
            if (!dir.Exists)
                throw new DirectoryNotFoundException("目录不存在: " + path);

            result.Add(new { name = "..", isDir = true, size = (long)0, modified = "", parent = true });

            DirectoryInfo[] subs;
            try { subs = dir.GetDirectories(); }
            catch { subs = new DirectoryInfo[0]; }
            foreach (DirectoryInfo s in subs)
            {
                result.Add(new
                {
                    name = s.Name,
                    isDir = true,
                    size = (long)0,
                    modified = s.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                    parent = false
                });
            }

            FileInfo[] files;
            try { files = dir.GetFiles(); }
            catch { files = new FileInfo[0]; }
            foreach (FileInfo f in files)
            {
                result.Add(new
                {
                    name = f.Name,
                    isDir = false,
                    size = f.Length,
                    modified = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                    parent = false
                });
            }
            return result;
        }

        public FileStream OpenRead(string path)
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, false);
        }

        public FileStream OpenWrite(string path)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);
            return new FileStream(path, FileMode.Create, FileAccess.Write);
        }

        public void Delete(string path)
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
            else if (File.Exists(path))
                File.Delete(path);
            else
                throw new FileNotFoundException("找不到: " + path);
        }

        public void Mkdir(string path)
        {
            Directory.CreateDirectory(path);
        }
    }
}
