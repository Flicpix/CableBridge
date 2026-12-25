import java.io.BufferedOutputStream;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.Paths;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.Enumeration;
import java.util.List;
import java.util.zip.CRC32;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;
import java.util.zip.ZipOutputStream;

/**
 * Builds the unsigned APK from the aapt2 link output plus classes.dex and native libraries.
 *
 * Unlike System.IO.Compression.ZipArchive (which always deflates), this writes
 * resources.arsc and lib/*.so with the STORED method as required by Android 11+
 * for targetSdk >= 30 (they are aligned afterwards by zipalign -p 4).
 */
public final class PackApk {

    public static void main(String[] args) throws Exception {
        if (args.length < 5) {
            System.err.println("usage: PackApk <base.apk> <out.apk> <classes.dex> <libs-dir> <abi> [<abi>...]");
            System.exit(2);
        }
        Path base = Paths.get(args[0]);
        Path out = Paths.get(args[1]);
        Path dex = Paths.get(args[2]);
        Path libsDir = Paths.get(args[3]);
        List<String> abis = new ArrayList<>(Arrays.asList(args).subList(4, args.length));

        try (ZipFile zin = new ZipFile(base.toFile());
             ZipOutputStream zos = new ZipOutputStream(new BufferedOutputStream(new FileOutputStream(out.toFile())))) {
            Enumeration<? extends ZipEntry> en = zin.entries();
            while (en.hasMoreElements()) {
                ZipEntry e = en.nextElement();
                if (e.isDirectory()) {
                    continue;
                }
                String name = e.getName();
                if (isSignatureFile(name)) {
                    continue;
                }
                if (mustStore(name)) {
                    addStored(zos, name, readAll(zin.getInputStream(e)));
                } else {
                    addDeflated(zos, name, zin.getInputStream(e));
                }
            }

            addDeflated(zos, "classes.dex", Files.newInputStream(dex));

            for (String abi : abis) {
                Path so = libsDir.resolve(abi).resolve("libhev-socks5-tunnel.so");
                if (!Files.isRegularFile(so)) {
                    throw new IOException("missing native library: " + so);
                }
                addStored(zos, "lib/" + abi + "/libhev-socks5-tunnel.so", Files.readAllBytes(so));
            }
        }
        System.out.println("packed " + out + " (" + Files.size(out) + " bytes)");
    }

    private static boolean isSignatureFile(String name) {
        if (!name.startsWith("META-INF/")) {
            return false;
        }
        String upper = name.toUpperCase();
        return upper.equals("META-INF/MANIFEST.MF")
                || upper.endsWith(".SF") || upper.endsWith(".RSA")
                || upper.endsWith(".DSA") || upper.endsWith(".EC");
    }

    /** Entries that must be stored uncompressed (and are then aligned by zipalign -p 4). */
    private static boolean mustStore(String name) {
        return name.equals("resources.arsc") || name.endsWith(".so");
    }

    private static void addStored(ZipOutputStream zos, String name, byte[] data) throws IOException {
        ZipEntry ne = new ZipEntry(name);
        ne.setMethod(ZipEntry.STORED);
        ne.setSize(data.length);
        ne.setCompressedSize(data.length);
        CRC32 crc = new CRC32();
        crc.update(data);
        ne.setCrc(crc.getValue());
        zos.putNextEntry(ne);
        zos.write(data);
        zos.closeEntry();
    }

    private static void addDeflated(ZipOutputStream zos, String name, InputStream in) throws IOException {
        try (InputStream src = in) {
            ZipEntry ne = new ZipEntry(name);
            ne.setMethod(ZipEntry.DEFLATED);
            zos.putNextEntry(ne);
            byte[] buf = new byte[65536];
            int n;
            while ((n = src.read(buf)) > 0) {
                zos.write(buf, 0, n);
            }
            zos.closeEntry();
        }
    }

    private static byte[] readAll(InputStream in) throws IOException {
        try (InputStream src = in) {
            ByteArrayOutputStream bos = new ByteArrayOutputStream();
            byte[] buf = new byte[65536];
            int n;
            while ((n = src.read(buf)) > 0) {
                bos.write(buf, 0, n);
            }
            return bos.toByteArray();
        }
    }
}
