package xml.launcher.window;

import java.lang.instrument.ClassFileTransformer;
import java.lang.instrument.Instrumentation;
import java.net.URL;
import java.net.URLClassLoader;
import java.io.File;
import java.util.jar.JarFile;

public final class FirstWindowAgent {
    public static void premain(String argument, Instrumentation instrumentation) {
        try {
            String[] fields = argument.split(",", -1);
            if (fields.length < 4 || fields.length > 5 || !fields[1].matches("[0-9A-F]{32}"))
                throw new IllegalArgumentException("Invalid child session");
            int port = Integer.parseInt(fields[0]);
            byte[] ticket = new byte[16];
            for (int i = 0; i < ticket.length; i++)
                ticket[i] = (byte) Integer.parseInt(fields[1].substring(2*i, 2*i+2), 16);
            URL jar = FirstWindowAgent.class.getProtectionDomain().getCodeSource().getLocation();
            File agent = new File(jar.toURI());
            String mapped = fields[2];
            if (mapped.startsWith("fabric:")) {
                mapped = mapped.substring("fabric:".length());
                // Knot accepts parent classes from explicitly registered system-library paths.
                String path = agent.getAbsolutePath();
                if (path.indexOf(File.pathSeparatorChar) < 0) {
                    String libraries = System.getProperty("fabric.systemLibraries", "");
                    System.setProperty("fabric.systemLibraries", libraries.isEmpty() ? path : libraries + File.pathSeparator + path);
                }
            }
            instrumentation.appendToBootstrapClassLoaderSearch(new JarFile(agent));
            boolean fabric341 = fields.length == 5 && fields[4].equals("3.4.1") && fields[2].startsWith("fabric:");
            boolean selected = fields[3].matches("[0-9a-f]{32}") &&
                fields[3].equals(System.getenv("XML_LAUNCHER_HOST_SESSION")) && (fields.length == 4 || fabric341);
            if (!selected) throw new IllegalStateException("Missing child session");
            String relativeDll = fabric341 ? "glfw/3.4.1/win-x64/glfw.dll" : "glfw/win-x64/glfw.dll";
            String nativeFile = new File(agent.getParentFile(), relativeDll).getAbsolutePath();
            String bindingHash = fabric341 ? "f32400d666ab0de59cdabb5d87f8ecf58773afca6e75fa40211e83ef5b84ea77" :
                "9ed75d9980c66e0df8138fbca9bf4623c18fedbab9599b16ac989a1e25e8a40f";
            Class.forName("xml.launcher.window.WindowBridge", true, null)
                .getMethod("configure", int.class, byte[].class, String.class, String.class)
                .invoke(null, port, ticket, mapped, nativeFile);
            // Neither ASM nor the transformer enters the game's class path.
            URLClassLoader tools = new URLClassLoader(new URL[] { new URL("jar:" + jar + "!/private/") }, null);
            ClassFileTransformer transformer = (ClassFileTransformer)
                tools.loadClass("xml.launcher.window.GlfwTransformer").getConstructor(String.class)
                    .newInstance(bindingHash);
            instrumentation.addTransformer(transformer);
            for (Class<?> loaded : instrumentation.getAllLoadedClasses()) {
                if (loaded.getName().equals("org.lwjgl.glfw.GLFW"))
                    throw new IllegalStateException("GLFW was loaded before window negotiation");
            }
        } catch (Exception | LinkageError unavailable) {
            throw new IllegalStateException("[XMLLauncher] Cannot initialize the required child-window bridge.", unavailable);
        }
    }
}
