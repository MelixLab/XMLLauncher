package xml.launcher.window;

import java.lang.instrument.ClassFileTransformer;
import java.security.ProtectionDomain;
import java.security.MessageDigest;
import java.util.HexFormat;
import org.objectweb.asm.*;
import static org.objectweb.asm.Opcodes.*;

/** Instrument the defining binding, including LWJGL in a loader's module layer. */
public final class GlfwTransformer implements ClassFileTransformer {
    private static final String GLFW = "org/lwjgl/glfw/GLFW";
    private static final String BRIDGE = "xml/launcher/window/WindowBridge";
    private static final String CREATE = "(IIJJJ)J";
    private static final String LOAD = "(Ljava/lang/Class;Ljava/lang/String;Ljava/lang/String;Z)Lorg/lwjgl/system/SharedLibrary;";
    private final String bindingHash;

    public GlfwTransformer(String bindingHash) { this.bindingHash = bindingHash; }

    public byte[] transform(Module module, ClassLoader loader, String name, Class<?> previous, ProtectionDomain domain, byte[] bytes) {
        if (!GLFW.equals(name)) return null;
        // Instrumentation treats transformer exceptions and null as permission to load the original class.
        // In an explicitly requested child session an unsupported binding must fail before native creation.
        try {
            Class<?> bridge = Class.forName("xml.launcher.window.WindowBridge", false, loader);
            if (bridge != Class.forName(bridge.getName(), false, null) ||
                !bindingHash.equals(HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(bytes))))
                return unsupported();
            return instrument(bytes);
        } catch (Exception | LinkageError unavailable) { return unsupported(); }
    }

    private static byte[] unsupported() {
        System.err.println("[XMLLauncher] Required GLFW child binding is incompatible with the loaded class or module.");
        return new byte[] { 0 }; // A nonempty invalid class is rejected by every JVM.
    }

    private static byte[] instrument(byte[] bytes) {
        ClassReader reader = new ClassReader(bytes);
        ClassWriter writer = new ClassWriter(reader, ClassWriter.COMPUTE_MAXS);
        final class Bindings extends ClassVisitor {
            int matched;
            Bindings() { super(ASM9, writer); }
            public MethodVisitor visitMethod(int access, String name, String desc, String sig, String[] errors) {
                if (name.equals("<clinit>"))
                    return new MethodVisitor(ASM9, super.visitMethod(access, name, desc, sig, errors)) {
                        public void visitMethodInsn(int op, String owner, String method, String type, boolean itf) {
                            if (op == INVOKESTATIC && owner.equals("org/lwjgl/system/Library") && method.equals("loadNative") && type.equals(LOAD)) {
                                matched++;
                                visitLdcInsn(new Handle(H_INVOKESTATIC, owner, method, type, false));
                                super.visitMethodInsn(INVOKESTATIC, "java/lang/invoke/MethodHandles", "lookup", "()Ljava/lang/invoke/MethodHandles$Lookup;", false);
                                super.visitMethodInsn(INVOKESTATIC, BRIDGE, "loadGlfw", "(Ljava/lang/Class;Ljava/lang/String;Ljava/lang/String;ZLjava/lang/invoke/MethodHandle;Ljava/lang/invoke/MethodHandles$Lookup;)Ljava/lang/Object;", false);
                                visitTypeInsn(CHECKCAST, "org/lwjgl/system/SharedLibrary");
                            } else super.visitMethodInsn(op, owner, method, type, itf);
                        }
                    };
                if ((access & (ACC_PUBLIC | ACC_STATIC | ACC_NATIVE)) != (ACC_PUBLIC | ACC_STATIC))
                    return super.visitMethod(access, name, desc, sig, errors);
                boolean create = name.equals("nglfwCreateWindow") && desc.equals(CREATE);
                if (create || name.equals("glfwShowWindow") && desc.equals("(J)V")) {
                    matched++;
                    String nativeMethod = create ? "xmlLauncherCreate" : "xmlLauncherShow";
                    MethodVisitor wrapper = super.visitMethod(access, name, desc, sig, errors);
                    wrapper.visitCode();
                    wrapper.visitLdcInsn(new Handle(H_INVOKESTATIC, GLFW, nativeMethod, desc, false));
                    wrapper.visitMethodInsn(INVOKESTATIC, "java/lang/invoke/MethodHandles", "lookup", "()Ljava/lang/invoke/MethodHandles$Lookup;", false);
                    if (create) {
                        wrapper.visitVarInsn(ILOAD, 0);
                        wrapper.visitVarInsn(ILOAD, 1);
                        wrapper.visitVarInsn(LLOAD, 2);
                        wrapper.visitVarInsn(LLOAD, 4);
                        wrapper.visitVarInsn(LLOAD, 6);
                        wrapper.visitMethodInsn(INVOKESTATIC, BRIDGE, "create", "(Ljava/lang/invoke/MethodHandle;Ljava/lang/invoke/MethodHandles$Lookup;IIJJJ)J", false);
                        wrapper.visitInsn(LRETURN);
                    } else {
                        wrapper.visitVarInsn(LLOAD, 0);
                        wrapper.visitMethodInsn(INVOKESTATIC, BRIDGE, "show", "(Ljava/lang/invoke/MethodHandle;Ljava/lang/invoke/MethodHandles$Lookup;J)V", false);
                        wrapper.visitInsn(RETURN);
                    }
                    wrapper.visitMaxs(0, 0);
                    wrapper.visitEnd();
                    return super.visitMethod(ACC_STATIC | ACC_PRIVATE | ACC_SYNTHETIC, nativeMethod, desc, sig, errors);
                }
                MethodVisitor original = super.visitMethod(access, name, desc, sig, errors);
                String method = name + desc;
                switch (method) {
                    case "glfwIconifyWindow(J)V": case "glfwRestoreWindow(J)V": case "glfwMaximizeWindow(J)V":
                    case "glfwDefaultWindowHints()V": case "glfwWindowHint(II)V":
                    case "glfwSetWindowPos(JII)V": case "glfwSetWindowMonitor(JJIIIII)V":
                    case "glfwSwapBuffers(J)V": case "glfwDestroyWindow(J)V": break;
                    case "glfwPollEvents()V": case "glfwGetWindowAttrib(JI)I": matched++;
                    default: return original;
                }
                matched++;
                return new MethodVisitor(ASM9, original) {
                    public void visitCode() {
                        super.visitCode();
                        if (method.equals("glfwIconifyWindow(J)V") || method.equals("glfwRestoreWindow(J)V") ||
                            method.equals("glfwMaximizeWindow(J)V")) {
                            visitVarInsn(LLOAD, 0);
                            visitMethodInsn(INVOKESTATIC, BRIDGE, "requireShown", "(J)V", false);
                        } else if (method.equals("glfwDefaultWindowHints()V")) {
                            visitMethodInsn(INVOKESTATIC, BRIDGE, "defaults", "()V", false);
                        } else if (method.equals("glfwWindowHint(II)V")) {
                            visitVarInsn(ILOAD, 0);
                            visitVarInsn(ILOAD, 1);
                            visitMethodInsn(INVOKESTATIC, BRIDGE, "hint", "(II)V", false);
                        } else if (method.equals("glfwSetWindowPos(JII)V") || method.equals("glfwSetWindowMonitor(JJIIIII)V")) {
                            visitVarInsn(LLOAD, 0);
                            if (name.equals("glfwSetWindowMonitor")) visitVarInsn(LLOAD, 2);
                            else visitInsn(LCONST_0);
                            visitMethodInsn(INVOKESTATIC, BRIDGE, "initialPlacementOwned", "(JJ)Z", false);
                            Label proceed = new Label();
                            visitJumpInsn(IFEQ, proceed);
                            visitInsn(RETURN);
                            visitLabel(proceed);
                            visitFrame(F_SAME, 0, null, 0, null);
                        } else {
                            visitVarInsn(LLOAD, 0);
                            visitMethodInsn(INVOKESTATIC, BRIDGE, name.equals("glfwDestroyWindow") ? "destroy" : "present", "(J)V", false);
                        }
                    }
                };
            }
        }
        Bindings bindings = new Bindings();
        reader.accept(bindings, 0);
        return bindings.matched == 14 ? writer.toByteArray() : unsupported();
    }
}
