package xml.launcher.early;

import java.lang.instrument.ClassFileTransformer;
import java.lang.instrument.Instrumentation;
import java.net.URL;
import java.net.URLClassLoader;

public final class EarlyAgent {
    public static void premain(String argument, Instrumentation instrumentation) {
        try {
            URL jar = EarlyAgent.class.getProtectionDomain().getCodeSource().getLocation();
            URLClassLoader tools = new URLClassLoader(new URL[] { new URL("jar:" + jar + "!/private/") }, null);
            ClassFileTransformer transformer = (ClassFileTransformer) tools
                    .loadClass("xml.launcher.early.EarlyTransformer").getConstructor().newInstance();
            instrumentation.addTransformer(transformer);
        } catch (Exception | LinkageError unavailable) {
            System.err.println("[XMLLauncher] Early framebuffer adaptation unavailable: " + unavailable);
        }
    }
}
