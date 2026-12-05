using System;
using System.Collections;
using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading.Tasks;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace RWBootstrap
{
    public static class GameDataInstaller
    {
        [Serializable] public class FileRecord { public string path, sha256; }
        [Serializable] public class Manifest { public string identity; public FileRecord[] files; }
        public static bool IsReady { get; private set; }
        public static string Error { get; private set; }

        public static IEnumerator Install()
        {
            string source = Path.Combine(Application.streamingAssetsPath, "RimWorldData");
            string target = Path.Combine(Application.persistentDataPath, "iOSGameData");
            var elapsed = Stopwatch.StartNew();
            var task = Task.Run(() =>
            {
                var manifest = ReadManifest(source);
                bool installed = InstallFiles(source, target, manifest);
                return (manifest.identity, installed);
            });
            while (!task.IsCompleted) yield return null;
            if (task.IsFaulted)
            {
                Error = task.Exception.GetBaseException().Message;
                Debug.LogException(task.Exception);
                yield break;
            }
            IsReady = true;
            var result = task.Result;
            BootLog.Write($"[DATA] {result.identity} {(result.installed ? "installed" : "cached")} in {elapsed.ElapsedMilliseconds} ms");
        }

        static Manifest ReadManifest(string source)
        {
            var result = JsonUtility.FromJson<Manifest>(File.ReadAllText(Path.Combine(source, "manifest.json")));
            if (result?.files == null || result.identity?.Length != 64 || result.identity.Trim("0123456789abcdef".ToCharArray()).Length != 0)
                throw new IOException("Bundled data manifest is invalid");
            return result;
        }

        static bool InstallFiles(string source, string target, Manifest manifest)
        {
            string marker = Path.Combine(target, ".bundled-version");
            if (File.Exists(marker) && File.ReadAllText(marker) == manifest.identity && Directory.Exists(Path.Combine(target, "Data"))) return false;
            string staging = Path.Combine(target, ".stage-" + manifest.identity);
            Directory.CreateDirectory(staging);
            string sourceRoot = Path.GetFullPath(source) + Path.DirectorySeparatorChar;
            string stageRoot = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
            var buffer = new byte[128 * 1024];
            using var hash = SHA256.Create();
            foreach (var record in manifest.files)
            {
                string input = Path.GetFullPath(Path.Combine(source, record.path));
                string output = Path.GetFullPath(Path.Combine(staging, record.path));
                if (!input.StartsWith(sourceRoot, StringComparison.Ordinal) || !output.StartsWith(stageRoot, StringComparison.Ordinal))
                    throw new IOException("Invalid bundled data path");
                Directory.CreateDirectory(Path.GetDirectoryName(output));
                // The shared copy buffer already batches I/O for both streams.
                using var inputStream = new FileStream(input, FileMode.Open, FileAccess.Read,
                    FileShare.Read, 1, FileOptions.SequentialScan);
                using var outputStream = new FileStream(output, FileMode.Create, FileAccess.Write,
                    FileShare.None, 1, FileOptions.SequentialScan);
                hash.Initialize();
                int count;
                while ((count = inputStream.Read(buffer, 0, buffer.Length)) != 0)
                {
                    hash.TransformBlock(buffer, 0, count, null, 0);
                    outputStream.Write(buffer, 0, count);
                }
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                if (BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant() != record.sha256)
                    throw new IOException("Bundled data validation failed: " + record.path);
            }
            string data = Path.Combine(target, "Data");
            string backup = null;
            if (Directory.Exists(data))
            {
                backup = Path.Combine(target, "Data.previous-" + DateTime.UtcNow.Ticks);
                Directory.Move(data, backup);
            }
            try
            {
                Directory.Move(Path.Combine(staging, "Data"), data);
            }
            catch
            {
                if (backup != null && !Directory.Exists(data)) Directory.Move(backup, data);
                throw;
            }
            File.WriteAllText(marker, manifest.identity);
            return true;
        }
    }
}
