package xml.launcher.early;

import static org.lwjgl.opengl.GL32C.*;

/** These static methods are copied into the loader class, which supplies its own LWJGL binding. */
final class PresentMethods {
    static void xmlPresent(int sx0, int sy0, int sx1, int sy1, int dx0, int dy0, int dx1, int dy1,
                           int mask, int filter, int[] scratch) {
        int width = dx1 - dx0;
        int height = dy1 - dy0;
        int sourceWidth = Math.abs(sx1 - sx0);
        int sourceHeight = Math.abs(sy1 - sy0);
        if (width <= 0 || height <= 0 || mask != GL_COLOR_BUFFER_BIT || filter != GL_NEAREST ||
                (sourceWidth == width && sourceHeight == height) ||
                glGetInteger(GL_DRAW_FRAMEBUFFER_BINDING) != 0 || glGetInteger(GL_SAMPLE_BUFFERS) == 0) {
            glBlitFramebuffer(sx0, sy0, sx1, sy1, dx0, dy0, dx1, dy1, mask, filter);
            return;
        }

        int source = glGetInteger(GL_READ_FRAMEBUFFER_BINDING);
        // A negative size remembers an unavailable allocation until the destination size changes.
        if (source == 0 || (scratch[2] == -width && scratch[3] == -height)) {
            glBlitFramebuffer(sx0, sy0, sx1, sy1, dx0, dy0, dx1, dy1, mask, filter);
            return;
        }
        if (scratch[2] != width || scratch[3] != height) {
            int limit = glGetInteger(GL_MAX_RENDERBUFFER_SIZE);
            boolean ready = false;
            if (width <= limit && height <= limit) {
                int previous = glGetInteger(GL_RENDERBUFFER_BINDING);
                if (scratch[0] == 0) scratch[0] = glGenFramebuffers();
                if (scratch[1] == 0) scratch[1] = glGenRenderbuffers();
                if (scratch[0] != 0 && scratch[1] != 0) {
                    glBindRenderbuffer(GL_RENDERBUFFER, scratch[1]);
                    glRenderbufferStorage(GL_RENDERBUFFER, GL_RGBA8, width, height);
                    ready = glGetRenderbufferParameteri(GL_RENDERBUFFER, GL_RENDERBUFFER_WIDTH) == width &&
                            glGetRenderbufferParameteri(GL_RENDERBUFFER, GL_RENDERBUFFER_HEIGHT) == height &&
                            glGetRenderbufferParameteri(GL_RENDERBUFFER, GL_RENDERBUFFER_SAMPLES) == 0;
                    glBindRenderbuffer(GL_RENDERBUFFER, previous);
                    glBindFramebuffer(GL_DRAW_FRAMEBUFFER, scratch[0]);
                    glFramebufferRenderbuffer(GL_DRAW_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_RENDERBUFFER, scratch[1]);
                    ready = ready && glCheckFramebufferStatus(GL_DRAW_FRAMEBUFFER) == GL_FRAMEBUFFER_COMPLETE;
                }
            }
            if (!ready) {
                glBindFramebuffer(GL_DRAW_FRAMEBUFFER, 0);
                scratch[2] = -width;
                scratch[3] = -height;
                glBlitFramebuffer(sx0, sy0, sx1, sy1, dx0, dy0, dx1, dy1, mask, filter);
                return;
            }
            scratch[2] = width;
            scratch[3] = height;
        } else {
            glBindFramebuffer(GL_DRAW_FRAMEBUFFER, scratch[0]);
        }

        // Scale and flip once in single-sample storage; apply the original scissor at the destination.
        boolean clipped = glIsEnabled(GL_SCISSOR_TEST);
        if (clipped) glDisable(GL_SCISSOR_TEST);
        glBlitFramebuffer(sx0, sy0, sx1, sy1, 0, 0, width, height, mask, filter);
        if (clipped) glEnable(GL_SCISSOR_TEST);
        glBindFramebuffer(GL_READ_FRAMEBUFFER, scratch[0]);
        glBindFramebuffer(GL_DRAW_FRAMEBUFFER, 0);
        glBlitFramebuffer(0, 0, width, height, dx0, dy0, dx1, dy1, mask, filter);
        glBindFramebuffer(GL_READ_FRAMEBUFFER, source);
        if (scratch[4] == 0) {
            scratch[4] = 1;
            if (Boolean.getBoolean("xml.launcher.earlyPresent.trace")) {
                System.err.printf("[XMLLauncher] early present %dx%d -> %dx%d, default samples=%d%n",
                        sourceWidth, sourceHeight, width, height, glGetInteger(GL_SAMPLES));
            }
        }
    }

    static void xmlRelease(int[] scratch) {
        if (scratch[0] != 0) glDeleteFramebuffers(scratch[0]);
        if (scratch[1] != 0) glDeleteRenderbuffers(scratch[1]);
        scratch[0] = scratch[1] = scratch[2] = scratch[3] = 0;
    }
}
