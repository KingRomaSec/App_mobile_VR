package com.vrkiosk;

import java.io.BufferedInputStream;
import java.io.BufferedOutputStream;
import java.io.BufferedReader;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.File;
import java.io.FileReader;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * Client du service "écran virtuel" (VRServer, lancé par ADB) : reçoit l'image de l'application
 * affichée sur l'écran virtuel et lui envoie les touchers / touches.
 */
public final class AppStreamBridge {

    private static final int PORT = 38417;
    private static final ExecutorService SENDER = Executors.newSingleThreadExecutor();
    private static final Object LOCK = new Object();

    private static volatile Socket socket;
    private static volatile DataOutputStream out;
    private static volatile boolean connecting;

    // Dernière image reçue (protégée par LOCK)
    private static byte[] latest;
    private static byte[] spare;
    private static int latestW, latestH;
    private static long frameCounter;

    // Copie lue par Unity
    private static ByteBuffer unityBuffer;
    private static int unityW, unityH;

    private AppStreamBridge() {}

    public static boolean isConnected() {
        Socket s = socket;
        return s != null && s.isConnected() && !s.isClosed();
    }

    /** Tente la connexion en arrière-plan (sans effet si déjà connecté). */
    public static void connect(final String tokenFile) {
        if (isConnected() || connecting) return;
        connecting = true;
        new Thread(new Runnable() {
            @Override
            public void run() {
                try {
                    String token;
                    try (BufferedReader r = new BufferedReader(new FileReader(new File(tokenFile)))) {
                        token = r.readLine();
                    }
                    if (token == null || token.trim().isEmpty()) return;

                    Socket s = new Socket();
                    s.setTcpNoDelay(true);
                    s.connect(new InetSocketAddress(InetAddress.getByName("127.0.0.1"), PORT), 1500);
                    DataOutputStream o = new DataOutputStream(new BufferedOutputStream(s.getOutputStream()));
                    o.writeUTF(token.trim());
                    o.flush();
                    out = o;
                    socket = s;
                    connecting = false;
                    android.util.Log.i("VRKiosk", "écran virtuel : connecté");
                    readLoop(s);
                } catch (Exception e) {
                    android.util.Log.i("VRKiosk", "écran virtuel indisponible : " + e);
                } finally {
                    connecting = false;
                    disconnect();
                }
            }
        }, "vrkiosk-stream").start();
    }

    private static void disconnect() {
        Socket s = socket;
        socket = null;
        out = null;
        if (s != null) {
            try {
                s.close();
            } catch (Exception ignored) {
            }
        }
    }

    private static void readLoop(Socket s) throws Exception {
        DataInputStream in = new DataInputStream(new BufferedInputStream(s.getInputStream(), 1 << 16));
        while (true) {
            int type = in.readUnsignedByte();
            if (type == 'F') {
                int w = in.readInt(), h = in.readInt();
                int size = w * h * 4;
                if (w <= 0 || h <= 0 || w > 4096 || h > 4096) throw new IllegalStateException("taille " + w + "x" + h);
                byte[] target;
                synchronized (LOCK) {
                    target = spare;
                    spare = null;
                }
                if (target == null || target.length != size) target = new byte[size];
                in.readFully(target, 0, size);
                synchronized (LOCK) {
                    spare = latest;
                    latest = target;
                    latestW = w;
                    latestH = h;
                    frameCounter++;
                }
            } else if (type == 'M') {
                android.util.Log.i("VRKiosk", "serveur : " + in.readUTF());
            } else {
                throw new IllegalStateException("message inconnu " + type);
            }
        }
    }

    /** Numéro de la dernière image reçue (change à chaque nouvelle image). */
    public static long frameCounter() {
        synchronized (LOCK) {
            return frameCounter;
        }
    }

    /** Copie la dernière image dans un tampon direct lisible par Unity. Retourne null s'il n'y en a pas. */
    public static ByteBuffer acquireFrame() {
        synchronized (LOCK) {
            if (latest == null) return null;
            int size = latestW * latestH * 4;
            if (unityBuffer == null || unityBuffer.capacity() != size) unityBuffer = ByteBuffer.allocateDirect(size);
            unityBuffer.clear();
            unityBuffer.put(latest, 0, size);
            unityW = latestW;
            unityH = latestH;
            return unityBuffer;
        }
    }

    public static int frameWidth() {
        return unityW;
    }

    public static int frameHeight() {
        return unityH;
    }

    private interface Command {
        void write(DataOutputStream o) throws Exception;
    }

    private static void send(final Command command) {
        SENDER.execute(new Runnable() {
            @Override
            public void run() {
                DataOutputStream o = out;
                if (o == null) return;
                try {
                    command.write(o);
                    o.flush();
                } catch (Exception e) {
                    disconnect();
                }
            }
        });
    }

    public static void startApp(final int w, final int h, final int dpi, final String component) {
        synchronized (LOCK) {
            latest = null; // l'ancienne image ne doit pas réapparaître
        }
        send(new Command() {
            @Override
            public void write(DataOutputStream o) throws Exception {
                o.writeByte('S');
                o.writeInt(w);
                o.writeInt(h);
                o.writeInt(dpi);
                o.writeUTF(component);
            }
        });
    }

    public static void resize(final int w, final int h, final int dpi) {
        send(new Command() {
            @Override
            public void write(DataOutputStream o) throws Exception {
                o.writeByte('R');
                o.writeInt(w);
                o.writeInt(h);
                o.writeInt(dpi);
            }
        });
    }

    /** action : 0 = appui, 1 = relâche, 2 = déplace. */
    public static void touch(final int action, final float x, final float y) {
        send(new Command() {
            @Override
            public void write(DataOutputStream o) throws Exception {
                o.writeByte('T');
                o.writeInt(action);
                o.writeFloat(x);
                o.writeFloat(y);
            }
        });
    }

    public static void key(final int code) {
        send(new Command() {
            @Override
            public void write(DataOutputStream o) throws Exception {
                o.writeByte('K');
                o.writeInt(code);
            }
        });
    }

    public static void swipe(final int direction) {
        send(new Command() {
            @Override
            public void write(DataOutputStream o) throws Exception {
                o.writeByte('W');
                o.writeInt(direction);
            }
        });
    }
}
