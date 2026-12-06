# LingoDock · 词坞

Windows 10/11 上可悬浮、贴边自动隐藏的中英双向词典。默认英译中；输入中文自动切换为中译英，并显示拼音。

[![Release](https://img.shields.io/github/v/release/amd47802574/LingoDock?label=release)](https://github.com/amd47802574/LingoDock/releases/latest)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-74E4B0)](https://github.com/amd47802574/LingoDock/releases/latest)

**[下载 Windows x64 便携版 EXE](https://github.com/amd47802574/LingoDock/releases/download/v1.3.0/LingoDock.exe)** · **[下载 ZIP 完整包](https://github.com/amd47802574/LingoDock/releases/download/v1.3.0/LingoDock-1.3.0-win-x64.zip)**

![LingoDock 预览](Assets/preview.png)

## 功能

- **中英双向**：默认英译中，中文输入自动识别为中译英，并显示拼音。
- **悬浮贴边**：拖到屏幕左/右边缘自动吸附，鼠标离开收起为窄边，移入立即展开。
- **全局快捷键**：`Ctrl + Alt + E` 显示/隐藏，`Ctrl + Alt + D` 聚焦搜索框。
- **完整词条**：音标、释义、考试标签、双语例句、词组、词形变化和近义词。
- **发音与缓存**：英/美发音先缓存到本机再播放；查过的词可离线查看。
- **低内存驻留**：贴边隐藏 12 秒后自动整理内存，实测空闲工作集约 27 MB。
- **托盘与单实例**：托盘右键提供“显示主窗口”“开机自启动”和“退出 LingoDock”；主窗口不占任务栏，重复启动只唤醒已有窗口。

## 下载与运行

1. 下载上方 EXE，或解压 ZIP 后运行 `LingoDock.exe`。
2. 程序为 Windows x64 自包含单文件，无需预装 .NET。
3. 未购买代码签名证书，首次运行如提示“未知发布者”，选择“更多信息 → 仍要运行”。

## 使用

| 操作 | 效果 |
|---|---|
| 输入英文或中文后回车 | 自动识别并英译中 / 中译英 |
| 鼠标移到屏幕边缘窄条 | 展开贴边窗口 |
| 拖动标题栏到左/右边缘 | 吸附并贴边 |
| 点击标题栏图钉 | 保持展开，暂停自动隐藏 |
| `Ctrl + Alt + E` / `Ctrl + Alt + D` | 显示隐藏 / 聚焦搜索框 |
| `Esc` | 关闭联想词、清空输入或收起到侧边 |
| 托盘右键 | 显示主窗口 / 开机自启动 / 退出 LingoDock |

## 从源码构建

需要 Windows 与 .NET 10 SDK。

```powershell
git clone https://github.com/amd47802574/LingoDock.git
cd LingoDock
dotnet build .\LingoDock.csproj -c Release
```

生成便携单文件版：

```powershell
powershell -ExecutionPolicy Bypass -File .\build-portable.ps1
```

## 实现与数据

- WPF + .NET 10 原生桌面应用，无浏览器壳。
- 词条、拼音、例句来自 `dict.youdao.com/jsonapi`；英文释义可由 `dictionaryapi.dev` 补充。
- 发音音频来自 `dict.youdao.com/dictvoice`，缓存于 `%LocalAppData%\LingoDock\AudioCache`。
- 查询历史、缓存和设置保存在 `%AppData%\LingoDock\state.json`，不含遥测或广告。
- 输入内容仅发送给上述在线词典服务；应用不上传本地文件。

## 许可

[MIT License](LICENSE)
