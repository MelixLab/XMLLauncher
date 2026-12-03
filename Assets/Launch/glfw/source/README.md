# GLFW Win32 子窗后端

此模块基于 LWJGL 3.3.3 的 Windows x64 GLFW 分发源码修改。其原生 JAR 中的 `glfw.dll.git` 记录 GLFW 上游提交 `3eaf1255b29fdf5c2895856c7be7d7185ef2b241`。构建使用其上包含 LWJGL 扩展和构建配置的 [LWJGL CI 提交](https://github.com/LWJGL-CI/glfw/commit/45fa472b0e438420123b03dddc5f1db3e37db22a)。原许可证随 DLL 分发。

## 发行范围

| 项目 | SHA-256 |
| --- | --- |
| `lwjgl-glfw-3.3.3.jar` | `bedc757fd2b1b255146db26b74b9cbd1fcf5644b89b47b104fa721c741604259` |
| `lwjgl-glfw-3.3.3-natives-windows.jar` | `98155b451dfc6f585089dec77a12f9c05789c4dceb8da472f9d308160101a70d` |
| 上述原生 JAR 中的 `glfw.dll` | `affa7e54eb0dedce4a5721c327c1a16035edbbd039cd402e08107d6d2d55eb1a` |
| 本项目的 `Assets/Launch/glfw/win-x64/glfw.dll` | `78cc05851abee19aec54b8b5deadf86c2f75cabb022c38993c2238a870fde548` |

发行选择应同时核对实际绑定、Windows x64 原生分发、已加载模块的绝对路径、发布摘要和 `int xmlLauncherGlfwChildAbi(void)` 返回值 `1`。该 DLL 保留原厂全部 140 个导出，仅增加上述能力查询函数。对该组合的原版 1.21.4、Forge 55.0.4 和 NeoForge 21.5.40-beta 默认 early-window 已做实机验证。自定义 OpenGL 提供者、其他平台及其他原生分发需单独核验。

## 宿主协议

启动器为本次协作 JVM 设置 `XML_LAUNCHER_HOST_SESSION`，值为 GUID 的 32 位小写十六进制表示。游戏桥创建隐藏的、初始为窗口模式的 GLFW 窗口。宿主验证进程与会话，在 ACK 前设置其直接顶层父窗、`WS_CHILD`、完整客户区、兄弟层序和 `SetPropW(game, L"XMLLauncher.GameHost.<session>", (HANDLE)1)`。该属性用于识别完成宿主握手的窗口，会话身份由握手双方验证。

当宿主在首显前调整子窗而游戏尚未安装窗口尺寸回调时，后端在注册后经窗口事件循环传送实际客户区尺寸；之后按正常调整大小事件更新。

在匹配窗口上，焦点条件是当前线程的 active 为宿主且 focus 为游戏。宿主已激活时，游戏子窗收到客户区鼠标按下会先取回键盘焦点，再向游戏分派鼠标按键。`glfwSetInputMode` 和真实失焦消息继续走游戏线程内原有的 raw 注册、禁用光标和释放逻辑。子窗捕获期间父窗平移时，游戏事件泵在客户原点变化后刷新自己已有的裁剪。宿主控制客户区、装饰、层序和窗口模式。正常结束托管时先让游戏失焦，再清除属性、父子关系及样式。独立窗口使用原厂的焦点和布局路径。

## 重新构建

需要 Windows x64、Visual Studio 的 C++ 工具、Windows SDK、CMake、Git 和 Python 3。脚本核对固定源码 ZIP 的 SHA-256，应用本目录的补丁，使用静态 CRT 构建 GLFW。结果写入 `obj/glfw-child-build/glfw.dll` 并打印摘要。

```powershell
python Assets/Launch/glfw/source/build.py --generator "Visual Studio 18 2026"
```

`--archive` 接受本地的同一源码 ZIP，`--cmake` 接受 CMake 可执行文件的路径。本次编译使用 MSVC 14.52.37025。相同工具链在两个不同路径生成了相同的 DLL。在其他工具链重新发布时需重新核对导出及行为，并更新发行选择器的摘要。
