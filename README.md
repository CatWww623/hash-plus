# Hash Plus

Hash Plus 是一个 Windows 文件哈希计算工具。可以通过“浏览”或拖入文件批量计算 MD5、SHA-1、CRC32、SHA-256、SHA-384 和 SHA-512。默认选中全部算法，可按需取消勾选。

- 同一个文件分块读取一次，选中的算法在后台并行计算。
- 支持复制、保存和清除结果，可以在计算中停止当前批次。
- 点击“窗口置顶”可让窗口保持在普通窗口上方，再次点击取消。

## 运行

适用于 64 位 Windows 10 / Windows 11，建议使用 .NET Framework 4.8 或 4.8.1。Windows 11 自带兼容版本。构建后的 `hash-plus.exe` 可作为单个文件复制运行，使用系统的 .NET Framework。

[Windows 与内置 .NET Framework 版本对照](https://learn.microsoft.com/zh-cn/dotnet/framework/install/on-windows-10)

## 从源码构建和验证

在 64 位 Windows 上，从仓库根目录使用 PowerShell 运行以下命令。构建脚本使用系统 .NET Framework 自带的 C# 编译器。

```powershell
.\src\build.ps1
.\tests\verify.ps1
```

构建产物为仓库根目录下的 `hash-plus.exe`。测试脚本覆盖六种算法的结果、空文件、读取边界、大文件和取消行为，并在 `tests\artifacts` 下生成约 264 MiB 的合成样本。

## 许可证

本项目采用 [MIT 许可证](LICENSE)。
