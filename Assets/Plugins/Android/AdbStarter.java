package com.vrkiosk;

import android.content.Context;
import android.util.Base64;

import java.io.DataInputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.math.BigInteger;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.security.KeyFactory;
import java.security.KeyPair;
import java.security.KeyPairGenerator;
import java.security.PrivateKey;
import java.security.SecureRandom;
import java.security.interfaces.RSAPrivateCrtKey;
import java.security.spec.PKCS8EncodedKeySpec;
import java.security.spec.RSAPublicKeySpec;

import javax.crypto.Cipher;

/**
 * Démarre le service d'écran virtuel (VRServer) sans PC : l'application se connecte au démon ADB
 * du téléphone (ADB par réseau, port 5555, activé une fois avec "adb tcpip 5555") et lui demande
 * de lancer le service avec les droits du shell. La connexion reste ouverte tant que le service tourne.
 *
 * Client ADB minimal : CNXN, AUTH (signature RSA puis clé publique), OPEN "shell:", WRTE/OKAY/CLSE.
 * À la première connexion, Android affiche « Autoriser le débogage ? » : cocher « Toujours autoriser ».
 */
public final class AdbStarter {

    private static final int ADB_PORT = 5555;
    private static final int A_CNXN = 0x4e584e43, A_AUTH = 0x48545541, A_OPEN = 0x4e45504f,
            A_OKAY = 0x59414b4f, A_CLSE = 0x45534c43, A_WRTE = 0x45545257;
    private static final byte[] SHA1_PREFIX = {
            0x30, 0x21, 0x30, 0x09, 0x06, 0x05, 0x2b, 0x0e, 0x03, 0x02, 0x1a, 0x05, 0x00, 0x04, 0x14};

    /** "", "connecting", "waiting-auth", "refused", "started" ou "error". */
    private static volatile String status = "";
    private static volatile boolean running;

    private AdbStarter() {}

    public static String status() {
        return status;
    }

    public static boolean isRunning() {
        return running;
    }

    /** Lance (en arrière-plan) le service d'écran virtuel via le démon ADB local. */
    public static void start(final Context context) {
        if (running) return;
        running = true;
        status = "connecting";
        new Thread(new Runnable() {
            @Override
            public void run() {
                try {
                    status = launch(context.getApplicationContext());
                } catch (java.net.ConnectException e) {
                    status = "refused";
                } catch (Exception e) {
                    // Connexion coupée (ADB redémarré par un branchement USB...) : le service est mort avec elle
                    android.util.Log.w("VRKiosk", "service d'écran virtuel : " + e);
                    status = "started".equals(status) ? "" : "error";
                } finally {
                    running = false;
                }
            }
        }, "vrkiosk-adb").start();
    }

    private static String launch(Context context) throws Exception {
        File dir = context.getExternalFilesDir(null);
        if (dir == null) throw new IllegalStateException("stockage indisponible");

        // 1. Programme du service et jeton, lisibles par le shell
        File jar = new File(dir, "vrserver.jar");
        try (InputStream in = context.getAssets().open("vrserver.bin"); OutputStream out = new FileOutputStream(jar)) {
            byte[] buffer = new byte[8192];
            int n;
            while ((n = in.read(buffer)) > 0) out.write(buffer, 0, n);
        }
        String token = writeToken(new File(dir, "vrserver.token"));

        String command = "cp '" + jar.getAbsolutePath() + "' /data/local/tmp/vrserver.jar; "
                // Arrête un ancien service, sans tuer ce shell (sa ligne de commande contient aussi le nom)
                + "for p in $(pgrep -f com.vrkiosk.server.Main); do [ \"$p\" != \"$$\" ] && kill $p; done; "
                + "CLASSPATH=/data/local/tmp/vrserver.jar exec app_process / com.vrkiosk.server.Main "
                + token + " 2>&1";

        // 2. Connexion au démon ADB du téléphone
        KeyPair keys = loadOrCreateKey(new File(context.getFilesDir(), "adbkey"));
        Socket socket = new Socket();
        try {
            socket.setTcpNoDelay(true);
            socket.connect(new InetSocketAddress(InetAddress.getByName("127.0.0.1"), ADB_PORT), 1500);
            socket.setSoTimeout(90000); // laisse le temps de répondre à « Autoriser le débogage ? »
            DataInputStream in = new DataInputStream(socket.getInputStream());
            OutputStream out = socket.getOutputStream();

            send(out, A_CNXN, 0x01000000, 4096, "host::\0".getBytes(StandardCharsets.UTF_8));

            boolean signatureSent = false, keySent = false;
            int remoteId = 0;
            while (true) {
                byte[] head = new byte[24];
                in.readFully(head);
                ByteBuffer h = ByteBuffer.wrap(head).order(ByteOrder.LITTLE_ENDIAN);
                int cmd = h.getInt(), arg0 = h.getInt(), arg1 = h.getInt(), length = h.getInt();
                if (length < 0 || length > (1 << 20)) throw new IllegalStateException("message ADB invalide");
                byte[] data = new byte[length];
                in.readFully(data);

                if (cmd == A_AUTH && arg0 == 1) {
                    if (!signatureSent) {
                        signatureSent = true;
                        Cipher cipher = Cipher.getInstance("RSA/ECB/PKCS1Padding");
                        cipher.init(Cipher.ENCRYPT_MODE, keys.getPrivate());
                        cipher.update(SHA1_PREFIX);
                        send(out, A_AUTH, 2, 0, cipher.doFinal(data));
                    } else if (!keySent) {
                        keySent = true;
                        status = "waiting-auth";
                        send(out, A_AUTH, 3, 0, adbPublicKey(keys));
                    } else {
                        return "error";
                    }
                } else if (cmd == A_CNXN) {
                    status = "connecting";
                    // Le service vit tant que cette connexion reste ouverte : ADB tue les programmes
                    // d'une connexion qui se ferme. On reste donc à l'écoute sans limite de temps.
                    socket.setSoTimeout(0);
                    send(out, A_OPEN, 1, 0, ("shell:" + command + "\0").getBytes(StandardCharsets.UTF_8));
                } else if (cmd == A_OKAY) {
                    remoteId = arg0;
                } else if (cmd == A_WRTE) {
                    send(out, A_OKAY, 1, arg0, new byte[0]);
                    String text = new String(data, StandardCharsets.UTF_8).trim();
                    if (!text.isEmpty()) android.util.Log.i("VRKiosk", text);
                    if (text.contains("en écoute")) status = "started";
                } else if (cmd == A_CLSE) {
                    send(out, A_CLSE, 1, remoteId != 0 ? remoteId : arg0, new byte[0]);
                    android.util.Log.i("VRKiosk", "service d'écran virtuel arrêté");
                    return "";
                }
            }
        } finally {
            try {
                socket.close();
            } catch (Exception ignored) {
            }
        }
    }

    private static void send(OutputStream out, int cmd, int arg0, int arg1, byte[] data) throws Exception {
        int sum = 0;
        for (byte b : data) sum += b & 0xff;
        ByteBuffer msg = ByteBuffer.allocate(24 + data.length).order(ByteOrder.LITTLE_ENDIAN);
        msg.putInt(cmd).putInt(arg0).putInt(arg1).putInt(data.length).putInt(sum).putInt(~cmd);
        msg.put(data);
        out.write(msg.array());
        out.flush();
    }

    private static String writeToken(File file) throws Exception {
        byte[] random = new byte[24];
        new SecureRandom().nextBytes(random);
        StringBuilder hex = new StringBuilder();
        for (byte b : random) hex.append(String.format("%02x", b & 0xff));
        file.delete();
        try (FileOutputStream out = new FileOutputStream(file)) {
            out.write(hex.toString().getBytes(StandardCharsets.UTF_8));
        }
        return hex.toString();
    }

    private static KeyPair loadOrCreateKey(File file) throws Exception {
        KeyFactory factory = KeyFactory.getInstance("RSA");
        if (file.exists()) {
            byte[] bytes = new byte[(int) file.length()];
            try (DataInputStream in = new DataInputStream(new FileInputStream(file))) {
                in.readFully(bytes);
            }
            PrivateKey priv = factory.generatePrivate(new PKCS8EncodedKeySpec(bytes));
            RSAPrivateCrtKey crt = (RSAPrivateCrtKey) priv;
            return new KeyPair(factory.generatePublic(
                    new RSAPublicKeySpec(crt.getModulus(), crt.getPublicExponent())), priv);
        }
        KeyPairGenerator generator = KeyPairGenerator.getInstance("RSA");
        generator.initialize(2048);
        KeyPair pair = generator.generateKeyPair();
        try (FileOutputStream out = new FileOutputStream(file)) {
            out.write(pair.getPrivate().getEncoded());
        }
        return pair;
    }

    /** Clé publique au format ADB (structure RSAPublicKey de mincrypt, en base64, suivie d'un nom). */
    private static byte[] adbPublicKey(KeyPair keys) {
        RSAPrivateCrtKey crt = (RSAPrivateCrtKey) keys.getPrivate();
        BigInteger n = crt.getModulus();
        BigInteger r32 = BigInteger.ONE.shiftLeft(32);
        BigInteger n0inv = r32.subtract(n.mod(r32).modInverse(r32));
        BigInteger rr = BigInteger.ONE.shiftLeft(4096).mod(n);

        ByteBuffer buffer = ByteBuffer.allocate(4 + 4 + 256 + 256 + 4).order(ByteOrder.LITTLE_ENDIAN);
        buffer.putInt(64);
        buffer.putInt(n0inv.intValue());
        buffer.put(littleEndian(n));
        buffer.put(littleEndian(rr));
        buffer.putInt(crt.getPublicExponent().intValue());
        String text = Base64.encodeToString(buffer.array(), Base64.NO_WRAP) + " vrkiosk@telephone\0";
        return text.getBytes(StandardCharsets.UTF_8);
    }

    private static byte[] littleEndian(BigInteger value) {
        byte[] big = value.toByteArray();
        byte[] out = new byte[256];
        for (int i = 0; i < 256; i++) {
            int src = big.length - 1 - i;
            out[i] = src >= 0 ? big[src] : 0;
        }
        return out;
    }
}
