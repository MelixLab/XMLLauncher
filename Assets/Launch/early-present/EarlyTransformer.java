package xml.launcher.early;

import java.io.InputStream;
import java.lang.instrument.ClassFileTransformer;
import java.security.MessageDigest;
import java.security.ProtectionDomain;
import java.util.HexFormat;
import java.util.Set;
import org.objectweb.asm.ClassReader;
import org.objectweb.asm.ClassVisitor;
import org.objectweb.asm.ClassWriter;
import org.objectweb.asm.MethodVisitor;
import static org.objectweb.asm.Opcodes.*;

public final class EarlyTransformer implements ClassFileTransformer {
    private static final Set<String> KNOWN = Set.of(
            "99c93eda08d80ad3acfbd5fadcfe87ec53d351c2ebc7d8c14a53170422387e5d", // Forge 52.0.24, 55.0.4
            "c934e6b398d2aeb3a28134fa6347be0cba7b9b6d958c26ffa3e05666883bd581", // Neo FML 4.0.31/38, 5.0.1
            "af968bdb35ca6f0597c45b0b0dc6d4ff56bc71131a8ac9bbc4e33450e9359ad2"); // Neo FML 7.0.10

    @Override
    public byte[] transform(ClassLoader loader, String owner, Class<?> existing, ProtectionDomain domain, byte[] data) {
        if (!("net/neoforged/fml/earlydisplay/EarlyFramebuffer".equals(owner) ||
                "net/minecraftforge/fml/earlydisplay/EarlyFramebuffer".equals(owner))) return null;
        try {
            String hash = HexFormat.of().formatHex(MessageDigest.getInstance("SHA-256").digest(data));
            if (!KNOWN.contains(hash)) return null;
            ClassReader reader = new ClassReader(data);
            ClassWriter writer = new ClassWriter(reader, ClassWriter.COMPUTE_MAXS);
            reader.accept(new ClassVisitor(ASM9, writer) {
                @Override
                public MethodVisitor visitMethod(int access, String name, String desc, String signature, String[] exceptions) {
                    MethodVisitor target = super.visitMethod(access, name, desc, signature, exceptions);
                    if (!name.equals("<init>") && !(name.equals("draw") && desc.equals("(II)V")) &&
                            !(name.equals("close") && desc.equals("()V"))) return target;
                    return new MethodVisitor(ASM9, target) {
                        @Override
                        public void visitCode() {
                            super.visitCode();
                            if (name.equals("close")) {
                                visitVarInsn(ALOAD, 0);
                                visitFieldInsn(GETFIELD, owner, "xmlScratch", "[I");
                                super.visitMethodInsn(INVOKESTATIC, owner, "xmlRelease", "([I)V", false);
                            }
                        }

                        @Override
                        public void visitInsn(int op) {
                            if (name.equals("<init>") && op == RETURN) {
                                visitVarInsn(ALOAD, 0);
                                super.visitInsn(ICONST_5);
                                visitIntInsn(NEWARRAY, T_INT);
                                visitFieldInsn(PUTFIELD, owner, "xmlScratch", "[I");
                            }
                            super.visitInsn(op);
                        }

                        @Override
                        public void visitMethodInsn(int op, String cls, String method, String type, boolean itf) {
                            if (name.equals("draw") && op == INVOKESTATIC && cls.equals("org/lwjgl/opengl/GL32C") &&
                                    method.equals("glBlitFramebuffer") && type.equals("(IIIIIIIIII)V")) {
                                visitVarInsn(ALOAD, 0);
                                visitFieldInsn(GETFIELD, owner, "xmlScratch", "[I");
                                super.visitMethodInsn(INVOKESTATIC, owner, "xmlPresent", "(IIIIIIIIII[I)V", false);
                            } else {
                                super.visitMethodInsn(op, cls, method, type, itf);
                            }
                        }
                    };
                }
            }, 0);
            writer.visitField(ACC_PRIVATE | ACC_FINAL, "xmlScratch", "[I", null, null).visitEnd();
            try (InputStream input = getClass().getResourceAsStream("PresentMethods.class")) {
                new ClassReader(input).accept(new ClassVisitor(ASM9) {
                    @Override
                    public MethodVisitor visitMethod(int access, String name, String desc, String signature, String[] exceptions) {
                        if (!name.equals("xmlPresent") && !name.equals("xmlRelease")) return null;
                        return writer.visitMethod(ACC_PRIVATE | ACC_STATIC, name, desc, signature, exceptions);
                    }
                }, ClassReader.SKIP_DEBUG);
            }
            if (Boolean.getBoolean("xml.launcher.earlyPresent.trace")) {
                System.err.println("[XMLLauncher] early present admitted " + owner);
            }
            return writer.toByteArray();
        } catch (Exception | LinkageError unavailable) {
            System.err.println("[XMLLauncher] Early framebuffer adaptation unavailable: " + unavailable);
            return null;
        }
    }
}
