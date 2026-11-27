using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HashPlus;

internal static class Verify
{
    private static int checks;

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new Exception(message);
        }
        checks++;
    }

    private static string ReferenceCrc(byte[] data)
    {
        uint crc = 0xffffffffU;
        foreach (byte item in data)
        {
            crc ^= item;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320U : crc >> 1;
            }
        }
        return (crc ^ 0xffffffffU).ToString("x8");
    }

    private static void CheckFile(string path, byte[] data)
    {
        File.WriteAllBytes(path, data);
        HashResult result = HashEngine.Calculate(path, HashEngine.Names, CancellationToken.None, null);
        Assert(result.Length == data.Length, "文件长度错误");
        foreach (string name in HashEngine.Names)
        {
            string expected;
            if (name == "CRC32")
            {
                expected = ReferenceCrc(data);
            }
            else
            {
                using (HashAlgorithm algorithm = HashAlgorithm.Create(name))
                {
                    expected = BitConverter.ToString(algorithm.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
                }
            }
            Assert(result.Digests[name] == expected, "交叉核对失败：" + name + " " + path);
        }
        Console.WriteLine("通过：" + Path.GetFileName(path) + "，六种算法交叉核对");
    }

    private static int Main(string[] args)
    {
        try
        {
            string directory = args[0];
            Directory.CreateDirectory(directory);
            CheckFile(Path.Combine(directory, "empty.bin"), new byte[0]);
            string abc = Path.Combine(directory, "abc.txt");
            CheckFile(abc, Encoding.ASCII.GetBytes("abc"));
            string[] expectedAbc =
            {
                "900150983cd24fb0d6963f7d28e17f72",
                "a9993e364706816aba3e25717850c26c9cd0d89d",
                "352441c2",
                "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
                "cb00753f45a35e8bb5a03d699ac65007272c32ab0eded1631a8b605a43ff5bed8086072ba1e7cc2358baeca134c825a7",
                "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f"
            };
            HashResult known = HashEngine.Calculate(abc, HashEngine.Names, CancellationToken.None, null);
            for (int i = 0; i < expectedAbc.Length; i++)
            {
                Assert(known.Digests[HashEngine.Names[i]] == expectedAbc[i], "已知向量不匹配：" + HashEngine.Names[i]);
            }
            CheckFile(Path.Combine(directory, "digits.txt"), Encoding.ASCII.GetBytes("123456789"));
            Random random = new Random(20261106);
            foreach (int size in new int[] { 55, 56, 63, 64, 65, 111, 112, 127, 128, 129, 1048575, 1048576, 1048577, 5 * 1048576 + 317 })
            {
                byte[] data = new byte[size];
                random.NextBytes(data);
                CheckFile(Path.Combine(directory, "边界-" + size + ".bin"), data);
            }
            HashResult single = HashEngine.Calculate(abc, new string[] { "SHA512" }, CancellationToken.None, null);
            Assert(single.Digests.Count == 1 && single.Digests["SHA512"] == expectedAbc[5], "单算法选择失败");
            bool missing = false;
            try
            {
                HashEngine.Calculate(Path.Combine(directory, "不存在.bin"), HashEngine.Names, CancellationToken.None, null);
            }
            catch (FileNotFoundException)
            {
                missing = true;
            }
            Assert(missing, "缺失文件未报错");
            using (FileStream locked = new FileStream(abc, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                bool denied = false;
                try
                {
                    HashEngine.Calculate(abc, HashEngine.Names, CancellationToken.None, null);
                }
                catch (IOException)
                {
                    denied = true;
                }
                Assert(denied, "锁定文件未报错");
            }
            string large = Path.Combine(directory, "large-256MiB.bin");
            using (FileStream stream = new FileStream(large, FileMode.Create, FileAccess.Write))
            {
                byte[] block = new byte[1048576];
                random.NextBytes(block);
                for (int i = 0; i < 256; i++)
                {
                    stream.Write(block, 0, block.Length);
                }
            }
            int threadBaseline = Process.GetCurrentProcess().Threads.Count;
            int threadPeak = threadBaseline;
            Stopwatch watch = Stopwatch.StartNew();
            HashResult largeResult = HashEngine.Calculate(large, HashEngine.Names, CancellationToken.None, (done, total) =>
            {
                threadPeak = Math.Max(threadPeak, Process.GetCurrentProcess().Threads.Count);
                Assert(done <= total, "进度超出文件长度");
            });
            watch.Stop();
            foreach (string name in HashEngine.Names.Where(name => name != "CRC32"))
            {
                using (HashAlgorithm algorithm = HashAlgorithm.Create(name))
                using (FileStream stream = File.OpenRead(large))
                {
                    string expected = BitConverter.ToString(algorithm.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
                    Assert(largeResult.Digests[name] == expected, "大文件失败：" + name);
                }
            }
            Console.WriteLine("通过：256 MiB 大文件，并行用时 {0:F2} 秒；新增线程峰值 {1}", watch.Elapsed.TotalSeconds, threadPeak - threadBaseline);
            using (CancellationTokenSource cancel = new CancellationTokenSource())
            {
                bool stopped = false;
                try
                {
                    HashEngine.Calculate(large, HashEngine.Names, cancel.Token, (done, total) => cancel.Cancel());
                }
                catch (OperationCanceledException)
                {
                    stopped = true;
                }
                Assert(stopped, "运行中取消失败");
                stopped = false;
                try
                {
                    HashEngine.Calculate(abc, HashEngine.Names, cancel.Token, null);
                }
                catch (OperationCanceledException)
                {
                    stopped = true;
                }
                Assert(stopped, "预先取消失败");
            }
            HashResult recovered = HashEngine.Calculate(abc, HashEngine.Names, CancellationToken.None, null);
            Assert(recovered.Digests["SHA256"] == expectedAbc[3], "取消后重新计算失败");
            Console.WriteLine("全部通过：" + checks + " 项断言。");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }
}
