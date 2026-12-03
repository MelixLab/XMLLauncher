package xml.launcher;

import java.io.DataInputStream;
import java.io.IOException;
import java.lang.reflect.InvocationTargetException;
import java.nio.charset.StandardCharsets;

/** Java 8 compatible entry point. The recorder writes the game arguments through inherited stdin. */
public final class SessionMain {
    private static String readString(DataInputStream input) throws IOException {
        int length = input.readInt();
        if (length < 0 || length > 1048576) throw new IOException("Invalid launch argument size");
        byte[] bytes = new byte[length];
        input.readFully(bytes);
        return new String(bytes, StandardCharsets.UTF_8);
    }

    public static void main(String[] unused) throws Throwable {
        DataInputStream input = new DataInputStream(System.in);
        if (input.readInt() != 0x584D4C31) throw new IOException("Invalid launch protocol");
        String entry = readString(input);
        int count = input.readInt();
        if (count < 0 || count > 32768) throw new IOException("Invalid launch argument count");
        String[] args = new String[count];
        for (int i = 0; i < count; i++) args[i] = readString(input);
        try {
            Class.forName(entry, true, ClassLoader.getSystemClassLoader())
                .getMethod("main", String[].class).invoke(null, (Object) args);
        } catch (InvocationTargetException ex) {
            throw ex.getCause();
        }
    }
}
