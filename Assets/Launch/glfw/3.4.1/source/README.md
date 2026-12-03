# LWJGL 3.4.1 的 Win32 子窗后端

此目录为 Fabric 26.1.2、Fabric Loader 0.19.5 使用的 LWJGL 3.4.1 build 2 Windows x64 分发提供合作子窗后端。游戏日志中的 LWJGL 版本字符串是 `3.4.1-snapshot`。选择时核对实际绑定和原生发行物的摘要；库的版本字符串只能用于诊断。

## 源码和发行物

原厂 natives JAR 的 `META-INF/windows/x64/org/lwjgl/glfw/glfw.dll.git` 记录 GLFW 上游提交 `9352d8fe93cd443be18157abe81f16500549aec0`。对应 LWJGL CI Win32 构建提交是 `05c553125f55f863567cf95fe65a0fdae916ff7d`，其父链依次包含 LWJGL IME 补丁 `0a5d0836ff518dfad8a7b9ed78f905788b27062e`、Wayland 补丁 `41f94bb6013ebf70fed17c4c9033d63fa14e139f` 和上述 GLFW 提交。Win32 CI 使用 `--skip 3` 将该上游 ID 写入 `.git` 文件。该 CI 提交时间为 2026-01-27 21:26:34 UTC，原厂 PE 时间戳为同日 21:28:38 UTC。[构建源码和工作流](https://github.com/LWJGL-CI/glfw/blob/05c553125f55f863567cf95fe65a0fdae916ff7d/.github/workflows/lwjgl.yml) · [IME 实现](https://github.com/LWJGL-CI/glfw/commit/0a5d0836ff518dfad8a7b9ed78f905788b27062e)

| 文件 | SHA-256 |
| --- | --- |
| `lwjgl-glfw-3.4.1.jar` | `c2d93964f0a8b2a846708c7fb1b0a095e7d79dce8ea4c543969ffef508027190` |
| JAR 中的 `org/lwjgl/glfw/GLFW.class` | `f32400d666ab0de59cdabb5d87f8ecf58773afca6e75fa40211e83ef5b84ea77` |
| `lwjgl-glfw-3.4.1-natives-windows.jar` | `20adab06c8f5bf1e3515a7e64db261cd83ca8131d674dc5f0af93b514deedac8` |
| 原厂 `glfw.dll` | `b0548e974e03b1bb597f9696b3f9d75df66af3cbea0b8246adcb2c79de0653af` |
| 本目录 `../win-x64/glfw.dll` | `aef7eabf23e14a34977cec246e6eeeb58af2eac88917e5dbc77d4e9970aff28d` |

## 子窗和输入

此修改沿用 `xmlLauncherGlfwChildAbi() == 1`。宿主在隐藏窗口上验证进程，设置父窗、`WS_CHILD`、层序和 `XMLLauncher.GameHost.<session>` 属性后应答。仅对具有同一 `XML_LAUNCHER_HOST_SESSION` 标记的游戏子窗，GLFW 以宿主 active 和子窗 focus 同时成立为聚焦条件。游戏线程继续负责 raw mouse、失焦释放和恢复。父窗移动时游戏事件泵更新现有裁剪。宿主控制受管子窗大小、层序和窗口模式。3.5.0 的 `GLFW_WIN32_SHOWDEFAULT` 和 `STARTUPINFO` 处理保留在普通窗口分支。

构建继承原厂 148 个导出以及 Win32 IME、字符、候选和预编辑消息处理。修改仅涉及 GLFW 的 `win32_init.c`、`win32_platform.h` 和 `win32_window.c`。发布资源为 `../win-x64/glfw.dll` 和 `../win-x64/GLFW-LICENSE.txt`。

## 构建

使用 Python 3、Git、CMake、Visual Studio C++ 和 Windows SDK。脚本验证固定提交源码包的 SHA-256，在 `obj/glfw-3.4.1-child-build` 内应用补丁并构建静态 CRT 的 x64 Release DLL。`--archive` 可指定已缓存的同一 ZIP，`--cmake` 可指定 CMake 路径。

```powershell
python Assets/Launch/glfw/3.4.1/source/build.py --generator "Visual Studio 18 2026"
```

原厂 CI 使用 VS 2022，原厂 PE 的链接器版本是 14.44。本次移植使用 MSVC 14.52.37025，独立重建生成了相同 SHA-256。切换工具链后重新核验发行摘要和行为。
