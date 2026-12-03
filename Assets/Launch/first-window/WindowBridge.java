package xml.launcher.window;

import java.io.*;
import java.lang.invoke.*;
import java.net.*;
import java.nio.file.*;
import java.security.MessageDigest;
import java.util.HexFormat;
import java.util.Set;
import java.util.concurrent.*;
import java.util.concurrent.atomic.AtomicBoolean;

/** Loaded by the bootstrap loader. Calls go back to the GLFW binding that created the window. */
public final class WindowBridge {
    private static final int VISIBLE = 0x20004;
    private static final StackWalker STACK = StackWalker.getInstance(StackWalker.Option.RETAIN_CLASS_REFERENCE);
    private static final Set<String> PROVIDERS = Set.of(
        "11835ec27700ee52f3a530b81792e6284fb4277dbcbc32589434688ad41353a5", // Forge 52.0.24
        "08b4d9474eb4ec35eecf4c276357396360f34a7b87a8ff4716f340397d42c36f", // Forge 55.0.4
        "d5604c7e689bd56e54706539f555d8c41aa6ff6a04d76d9029153bf508062658", // FML 4.0.31 / 5.0.1
        "bd1a0a80ac030ddf88f473571857ef8a56e48853043e1b5ec4d1bfd580fb4860", // FML 4.0.38
        "e59554e1541d8675396a80ea2c6176e29827ae3dc7ca546355b4ed87067a9a78"); // FML 7.0.10
    private static volatile boolean visible = true;
    private static final AtomicBoolean consumed = new AtomicBoolean();
    private static volatile long owned, beforePresent;
    private static volatile boolean provider;
    private static final ConcurrentMap<Long, Candidate> candidates = new ConcurrentHashMap<>();
    private static int port;
    private static byte[] ticket;
    private static String minecraftWindow;
    private static Path backend;
    private static final Set<Class<?>> childBindings = ConcurrentHashMap.newKeySet();

    public static void configure(int endpoint, byte[] nonce, String mapped, String nativeFile) {
        port = endpoint;
        ticket = nonce;
        minecraftWindow = mapped;
        backend = Path.of(nativeFile);
    }

    // Called only at the selected binding's normal public Library.loadNative invocation.
    // In an embedded session the native backend and ABI must match before any window can be created.
    public static Object loadGlfw(Class<?> glfw, String module, String configured, boolean bundled, MethodHandle load,
                                  MethodHandles.Lookup binding) throws Throwable {
        Object library = null;
        try {
            ClassLoader loader = glfw.getClassLoader();
            Class<?> config = Class.forName("org.lwjgl.system.Configuration", false, loader);
            Object option = binding.findStaticGetter(config, "GLFW_LIBRARY_NAME", config).invoke();
            Object override = binding.findVirtual(config, "get", MethodType.methodType(Object.class)).invoke(option);
            if (override == null) {
                library = load.invoke(glfw, module, backend.toString(), bundled);
                Class<?> shared = Class.forName("org.lwjgl.system.SharedLibrary", false, loader);
                String actual = (String)binding.findVirtual(shared, "getPath", MethodType.methodType(String.class)).invoke(library);
                if (actual != null && Files.isSameFile(backend, Path.of(actual))) {
                    long address = (long)binding.findVirtual(shared, "getFunctionAddress", MethodType.methodType(long.class, CharSequence.class))
                        .invoke(library, (CharSequence)"xmlLauncherGlfwChildAbi");
                    Class<?> jni = Class.forName("org.lwjgl.system.JNI", false, loader);
                    if (address != 0 && (int)api(binding, jni, "invokeI", int.class, long.class).invokeExact(address) == 1) {
                        childBindings.add(glfw);
                        trace("child ABI 1 " + actual);
                        return library;
                    }
                }
            }
        } catch (Exception | LinkageError unavailable) { trace(unavailable.toString()); }
        if (library instanceof AutoCloseable handle) handle.close();
        throw new IllegalStateException("[XMLLauncher] Required child GLFW ABI or library configuration did not match.");
    }
    public static void defaults() { visible = true; }
    public static void hint(int hint, int value) { if (hint == VISIBLE) visible = value != 0; }
    private static boolean constructor(StackWalker.StackFrame f) {
        String n = f.getClassName();
        return f.getMethodName().equals("<init>") && (n.equals(minecraftWindow) ||
            n.equals("com.mojang.blaze3d.platform.Window") || n.equals("net.minecraft.class_1041") || n.equals("net.minecraft.client.util.Window"));
    }
    private static boolean gameWindowCreate(StackWalker.StackFrame caller) {
        if (constructor(caller)) return true;
        if (!caller.getClassName().equals("com.mojang.blaze3d.platform.Window") ||
            !caller.getMethodName().equals("createGlfwWindow") ||
            !caller.getDescriptor().equals("(IILjava/lang/String;JLcom/mojang/blaze3d/systems/GpuBackend;)J")) return false;
        // 26.1.2 also exposes the factory publicly. Claim only the constructor's own window.
        Class<?> window = caller.getDeclaringClass();
        return STACK.walk(frames -> {
            var chain = frames.dropWhile(f -> f.getDeclaringClass() != window).limit(3).toList();
            trace("window factory " + chain);
            return chain.size() == 3 && chain.get(1).getDeclaringClass() == window &&
                chain.get(1).getMethodName().equals("createWindow") && chain.get(2).getDeclaringClass() == window &&
                constructor(chain.get(2));
        });
    }
    private static boolean fml(StackWalker.StackFrame f) {
        String n = f.getClassName();
        return n.equals("net.minecraftforge.fml.earlydisplay.DisplayWindow") || n.equals("net.neoforged.fml.earlydisplay.DisplayWindow");
    }
    private static boolean knownProvider(StackWalker.StackFrame f) throws Exception {
        if (!fml(f) || !f.getMethodName().equals("initWindow")) return false;
        // These providers return this exact window field to the Minecraft renderer at takeover.
        Class<?> type = f.getDeclaringClass();
        try (InputStream input = type.getResourceAsStream(type.getSimpleName() + ".class")) {
            return input != null && PROVIDERS.contains(HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(input.readAllBytes())));
        }
    }
    private record Candidate(MethodHandle poll, MethodHandle nativeWindow, MethodHandle attrib, boolean provider) { }
    private static MethodHandle api(MethodHandles.Lookup binding, Class<?> type, String name, Class<?> result, Class<?>... args) throws Exception {
        return binding.findStatic(type, name, MethodType.methodType(result, args));
    }
    private static void trace(String msg) {
        if (Boolean.getBoolean("xml.launcher.firstWindow.trace")) System.err.println("[XML first window] " + msg);
    }
    public static long create(MethodHandle original, MethodHandles.Lookup binding, int width, int height, long title, long monitor, long share) throws Throwable {
        Candidate candidate = null;
        MethodHandle hint = null, show = null;
        if (monitor != 0) throw new IllegalStateException("[XMLLauncher] A fullscreen window cannot start in the launcher.");
        if (!consumed.get() && share == 0) {
            try {
                Class<?> glfw = binding.lookupClass();
                StackWalker.StackFrame caller = STACK.walk(frames -> frames.filter(f -> f.getDeclaringClass() != WindowBridge.class &&
                    f.getDeclaringClass() != glfw).findFirst().orElseThrow());
                boolean early = knownProvider(caller);
                trace("create " + caller + " binding=" + glfw.getClassLoader() + " module=" + glfw.getModule() + " early=" + early);
                if (early || gameWindowCreate(caller)) {
                    Class<?> win32 = Class.forName("org.lwjgl.glfw.GLFWNativeWin32", false, glfw.getClassLoader());
                    hint = api(binding, glfw, "glfwWindowHint", void.class, int.class, int.class);
                    show = api(binding, glfw, "glfwShowWindow", void.class, long.class);
                    candidate = new Candidate(api(binding, glfw, "glfwPollEvents", void.class),
                        api(binding, win32, "glfwGetWin32Window", long.class, long.class),
                        api(binding, glfw, "glfwGetWindowAttrib", int.class, long.class, int.class), early);
                }
            } catch (Exception | LinkageError unsupported) { trace(unsupported.toString()); }
        }
        if (candidate == null) {
            // An explicitly hidden helper may exist alongside the renderer. Never offer it, or let it show.
            if (!visible) return (long) original.invokeExact(width, height, title, monitor, share);
            throw new IllegalStateException("[XMLLauncher] Unrecognized visible GLFW window creation in a child session.");
        }
        boolean automaticShow = visible;
        trace("create visibility " + (automaticShow ? "automatic" : "explicit show required"));
        long window;
        if (automaticShow) hint.invokeExact(VISIBLE, 0);
        try { window = (long) original.invokeExact(width, height, title, monitor, share); }
        finally { if (automaticShow) hint.invokeExact(VISIBLE, 1); }
        if (window != 0) {
            candidates.put(window, candidate);
            if (automaticShow) show.invokeExact(window);
        }
        return window;
    }
    public static void show(MethodHandle original, MethodHandles.Lookup binding, long window) throws Throwable {
        Candidate c = candidates.remove(window);
        if (window != 0 && window == owned) return; // The admitted window has already been shown.
        if (c == null || !consumed.compareAndSet(false, true) || !childBindings.contains(binding.lookupClass()))
            throw new IllegalStateException("[XMLLauncher] Unexpected GLFW show without a child-window offer.");
        trace("show " + binding.lookupClass().getModule() + " loader=" + binding.lookupClass().getClassLoader());
        long deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(5);
        try (Socket socket = new Socket(Proxy.NO_PROXY)) {
            long hwnd = (long)c.nativeWindow.invokeExact(window);
            if (Boolean.getBoolean("xml.launcher.firstWindow.trace"))
                trace("offering hwnd=" + hwnd + " visible=" + (int)c.attrib.invokeExact(window, VISIBLE));
            socket.connect(new InetSocketAddress(InetAddress.getByAddress(new byte[] {127, 0, 0, 1}), port), 1000);
            socket.setTcpNoDelay(true);
            socket.setSoTimeout(12);
            DataOutputStream out = new DataOutputStream(socket.getOutputStream());
            out.write(ticket);
            out.writeLong(hwnd);
            out.writeByte('C');
            out.flush();
            // Cross-thread SetWindowPos and style/owner changes may synchronously send window messages.
            while (System.nanoTime() - deadline < 0) {
                c.poll.invokeExact();
                int decision;
                try { decision = socket.getInputStream().read(); }
                catch (SocketTimeoutException pending) { continue; }
                if (decision != 'A' || System.nanoTime() - deadline >= 0) break;
                trace("ack before glfwShowWindow hwnd=" + hwnd);
                original.invokeExact(window);
                if ((int)c.attrib.invokeExact(window, VISIBLE) != 0) {
                    out.writeByte('S');
                    out.flush();
                    provider = c.provider;
                    beforePresent = owned = window;
                    return;
                }
                break;
            }
        } catch (IOException | RuntimeException | LinkageError unavailable) { trace(unavailable.toString()); }
        throw new IllegalStateException("[XMLLauncher] The launcher did not confirm the game window.");
    }
    public static boolean initialPlacementOwned(long window, long monitor) {
        if (monitor != 0) {
            requireShown(window);
            return true; // Keep an admitted world running in its host when F11 requests fullscreen.
        }
        if (window == 0 || window != owned) return false;
        if (window == beforePresent) return true;
        return provider && STACK.walk(frames -> frames.anyMatch(f -> constructor(f) || fml(f) &&
            (f.getMethodName().equals("setupMinecraftWindow") || f.getMethodName().equals("takeOverGlfwWindow"))));
    }
    public static void requireShown(long window) {
        if (window == 0 || window != owned) throw new IllegalStateException("[XMLLauncher] Cannot present an unadmitted GLFW window.");
    }
    public static void present(long window) { if (window == beforePresent) beforePresent = 0; }
    public static void destroy(long window) {
        candidates.remove(window);
        if (window == owned) { owned = 0; beforePresent = 0; }
    }
}
