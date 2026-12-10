package com.vrkiosk.server;

import android.content.AttributionSource;
import android.content.Context;
import android.content.ContextWrapper;
import android.graphics.PixelFormat;
import android.hardware.display.DisplayManager;
import android.hardware.display.VirtualDisplay;
import android.media.Image;
import android.media.ImageReader;
import android.os.Build;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.Looper;
import android.os.SystemClock;
import android.view.InputDevice;
import android.view.InputEvent;
import android.view.KeyCharacterMap;
import android.view.KeyEvent;
import android.view.MotionEvent;

import java.io.BufferedInputStream;
import java.io.BufferedOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.lang.reflect.Constructor;
import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.ByteBuffer;

/**
 * Service "écran virtuel" du casque VR. Lancé par ADB avec les droits du shell :
 *   CLASSPATH=/data/local/tmp/vrserver.jar app_process / com.vrkiosk.server.Main JETON
 *
 * Il crée un écran virtuel Android, y ouvre l'application demandée, envoie son image à
 * l'application VR (TCP local 127.0.0.1) et y injecte les touchers / touches reçus en retour.
 * Seule l'application VR connaît le jeton, les autres applications du téléphone sont refusées.
 *
 * Protocole (client → serveur), après le jeton (UTF) :
 *   'S' int largeur, int hauteur, int dpi, UTF composant   ouvrir une application
 *   'R' int largeur, int hauteur, int dpi                  changer la taille de l'écran
 *   'T' int action (0 appui, 1 relâche, 2 déplace), float x, float y
 *   'K' int code de touche Android
 *   'W' int direction (+1 = contenu suivant / vers le bas, -1 = vers le haut)
 * Serveur → client : 'F' int largeur, int hauteur, pixels RGBA ; 'M' UTF message.
 */
public final class Main {

    static final int PORT = 38417;

    private static Context context;
    private static Session current;

    public static void main(String[] args) throws Exception {
        if (args.length < 1 || args[0].length() < 16) {
            System.err.println("usage: Main <jeton>");
            return;
        }
        final String token = args[0];

        Looper.prepareMainLooper();
        context = new FakeContext(systemContext());

        final ServerSocket server = new ServerSocket(PORT, 2, InetAddress.getByName("127.0.0.1"));
        System.out.println("vrserver: en écoute sur 127.0.0.1:" + PORT);

        Thread accept = new Thread(new Runnable() {
            @Override
            public void run() {
                while (true) {
                    try {
                        Socket socket = server.accept();
                        socket.setTcpNoDelay(true);
                        Session session = new Session(socket, token);
                        synchronized (Main.class) {
                            if (current != null) current.close();
                            current = session;
                        }
                        session.start();
                    } catch (Exception e) {
                        System.err.println("vrserver: accept: " + e);
                    }
                }
            }
        }, "accept");
        accept.start();
        Looper.loop();
    }

    // ------------------------------------------------------------------ contexte système (shell)

    private static Context systemContext() throws Exception {
        Class<?> clazz = Class.forName("android.app.ActivityThread");
        Constructor<?> ctor = clazz.getDeclaredConstructor();
        ctor.setAccessible(true);
        Object thread = ctor.newInstance();

        Field currentField = clazz.getDeclaredField("sCurrentActivityThread");
        currentField.setAccessible(true);
        currentField.set(null, thread);

        Field systemField = clazz.getDeclaredField("mSystemThread");
        systemField.setAccessible(true);
        systemField.setBoolean(thread, true);

        // Sans contrôleur de configuration, getSystemContext() plante (Android 12+)
        try {
            Class<?> controllerClass = Class.forName("android.app.ConfigurationController");
            Constructor<?> controllerCtor =
                    controllerClass.getDeclaredConstructor(Class.forName("android.app.ActivityThreadInternal"));
            controllerCtor.setAccessible(true);
            Field controllerField = clazz.getDeclaredField("mConfigurationController");
            controllerField.setAccessible(true);
            controllerField.set(thread, controllerCtor.newInstance(thread));
        } catch (Throwable t) {
            System.err.println("vrserver: contrôleur de configuration indisponible : " + t);
        }

        Method getSystemContext = clazz.getDeclaredMethod("getSystemContext");
        return (Context) getSystemContext.invoke(thread);
    }

    /** Contexte qui se présente au système comme l'application "shell" (uid 2000). */
    static final class FakeContext extends ContextWrapper {
        static final String PACKAGE = "com.android.shell";

        FakeContext(Context base) {
            super(base);
        }

        @Override
        public String getPackageName() {
            return PACKAGE;
        }

        @Override
        public String getOpPackageName() {
            return PACKAGE;
        }

        @Override
        public AttributionSource getAttributionSource() {
            return new AttributionSource.Builder(2000).setPackageName(PACKAGE).build();
        }

        @Override
        public int getDeviceId() {
            return 0;
        }

        @Override
        public Context getApplicationContext() {
            return this;
        }
    }

    // ------------------------------------------------------------------ injection d'entrées

    private static Object inputManager;
    private static Method injectMethod;
    private static Method setDisplayIdMethod;

    private static synchronized void inject(InputEvent event, int displayId) {
        try {
            if (injectMethod == null) {
                Class<?> clazz;
                try {
                    clazz = Class.forName("android.hardware.input.InputManagerGlobal");
                    inputManager = clazz.getDeclaredMethod("getInstance").invoke(null);
                } catch (Throwable t) {
                    clazz = Class.forName("android.hardware.input.InputManager");
                    inputManager = clazz.getDeclaredMethod("getInstance").invoke(null);
                }
                injectMethod = clazz.getMethod("injectInputEvent", InputEvent.class, int.class);
                setDisplayIdMethod = InputEvent.class.getMethod("setDisplayId", int.class);
            }
            setDisplayIdMethod.invoke(event, displayId);
            injectMethod.invoke(inputManager, event, 0 /* asynchrone */);
        } catch (Throwable t) {
            System.err.println("vrserver: inject: " + t);
        }
    }

    private static void shell(String... command) {
        try {
            Process p = new ProcessBuilder(command).redirectErrorStream(true).start();
            p.getInputStream().close();
        } catch (Exception e) {
            System.err.println("vrserver: shell: " + e);
        }
    }

    // ------------------------------------------------------------------ une connexion de l'application VR

    static final class Session {
        private final Socket socket;
        private final String token;
        private final DataInputStream in;
        private final DataOutputStream out;
        private final HandlerThread imageThread = new HandlerThread("images");
        private Handler imageHandler;

        private VirtualDisplay display;
        private ImageReader reader;
        private int width, height;
        private String currentApp = "";
        private volatile boolean closed;

        // Dernière image en attente d'envoi
        private final Object frameLock = new Object();
        private byte[] pending;
        private byte[] spare;
        private int pendingW, pendingH;

        private long touchDownTime;

        Session(Socket socket, String token) throws Exception {
            this.socket = socket;
            this.token = token;
            this.in = new DataInputStream(new BufferedInputStream(socket.getInputStream()));
            this.out = new DataOutputStream(new BufferedOutputStream(socket.getOutputStream(), 1 << 16));
        }

        void start() {
            imageThread.start();
            imageHandler = new Handler(imageThread.getLooper());
            new Thread(new Runnable() {
                @Override
                public void run() {
                    readLoop();
                }
            }, "lecture").start();
            new Thread(new Runnable() {
                @Override
                public void run() {
                    writeLoop();
                }
            }, "envoi").start();
        }

        void close() {
            if (closed) return;
            closed = true;
            try {
                socket.close();
            } catch (Exception ignored) {
            }
            synchronized (frameLock) {
                frameLock.notifyAll();
            }
            synchronized (this) {
                if (display != null) display.release();
                display = null;
                if (reader != null) reader.close();
                reader = null;
            }
            imageThread.quitSafely();
            System.out.println("vrserver: session fermée");
        }

        private void readLoop() {
            try {
                if (!token.equals(in.readUTF())) {
                    System.err.println("vrserver: jeton refusé");
                    close();
                    return;
                }
                System.out.println("vrserver: application VR connectée");
                while (!closed) {
                    int command = in.readUnsignedByte();
                    switch (command) {
                        case 'S': {
                            int w = in.readInt(), h = in.readInt(), dpi = in.readInt();
                            String component = in.readUTF();
                            ensureDisplay(w, h, dpi);
                            startApp(component);
                            break;
                        }
                        case 'R': {
                            int w = in.readInt(), h = in.readInt(), dpi = in.readInt();
                            ensureDisplay(w, h, dpi);
                            break;
                        }
                        case 'T': {
                            int action = in.readInt();
                            float x = in.readFloat(), y = in.readFloat();
                            touch(action, x, y);
                            break;
                        }
                        case 'K':
                            key(in.readInt());
                            break;
                        case 'W':
                            swipe(in.readInt());
                            break;
                        default:
                            throw new IllegalStateException("commande inconnue " + command);
                    }
                }
            } catch (Throwable t) {
                if (!closed) System.err.println("vrserver: lecture: " + t);
            }
            close();
        }

        private void writeLoop() {
            try {
                while (!closed) {
                    byte[] frame;
                    int w, h;
                    synchronized (frameLock) {
                        while (pending == null && !closed) frameLock.wait();
                        if (closed) return;
                        frame = pending;
                        w = pendingW;
                        h = pendingH;
                        pending = null;
                    }
                    synchronized (out) {
                        out.writeByte('F');
                        out.writeInt(w);
                        out.writeInt(h);
                        out.write(frame, 0, w * h * 4);
                        out.flush();
                    }
                    synchronized (frameLock) {
                        spare = frame;
                    }
                }
            } catch (Throwable t) {
                if (!closed) System.err.println("vrserver: envoi: " + t);
                close();
            }
        }

        private void message(String text) {
            try {
                synchronized (out) {
                    out.writeByte('M');
                    out.writeUTF(text);
                    out.flush();
                }
            } catch (Exception ignored) {
            }
        }

        // -------------------------------------------------------------- écran virtuel

        private synchronized void ensureDisplay(int w, int h, int dpi) throws Exception {
            if (display != null && w == width && h == height) return;

            ImageReader newReader = ImageReader.newInstance(w, h, PixelFormat.RGBA_8888, 2);
            newReader.setOnImageAvailableListener(new ImageReader.OnImageAvailableListener() {
                @Override
                public void onImageAvailable(ImageReader r) {
                    onImage(r);
                }
            }, imageHandler);

            if (display == null) {
                int flags = 1        // PUBLIC
                        | (1 << 3)   // OWN_CONTENT_ONLY
                        | (1 << 6)   // SUPPORTS_TOUCH
                        | (1 << 8);  // DESTROY_CONTENT_ON_REMOVAL
                if (Build.VERSION.SDK_INT >= 33) {
                    flags |= (1 << 10)   // TRUSTED
                            | (1 << 11)  // OWN_DISPLAY_GROUP
                            | (1 << 12)  // ALWAYS_UNLOCKED
                            | (1 << 13); // TOUCH_FEEDBACK_DISABLED
                }
                if (Build.VERSION.SDK_INT >= 34) {
                    flags |= (1 << 14)   // OWN_FOCUS
                            | (1 << 15); // DEVICE_DISPLAY_GROUP
                }
                Constructor<DisplayManager> ctor = DisplayManager.class.getDeclaredConstructor(Context.class);
                ctor.setAccessible(true);
                DisplayManager dm = ctor.newInstance(context);
                display = dm.createVirtualDisplay("VR Kiosk", w, h, dpi, newReader.getSurface(), flags);
                int id = display.getDisplay().getDisplayId();
                System.out.println("vrserver: écran virtuel " + id + " créé (" + w + "x" + h + ")");
                // Clavier affiché sur l'écran virtuel plutôt que sur l'écran du téléphone
                shell("wm", "set-display-ime-policy", "-d", String.valueOf(id), "local");
            } else {
                display.resize(w, h, dpi);
                display.setSurface(newReader.getSurface());
            }
            if (reader != null) reader.close();
            reader = newReader;
            width = w;
            height = h;
        }

        private void onImage(ImageReader r) {
            Image image = null;
            try {
                image = r.acquireLatestImage();
                if (image == null) return;
                int w = image.getWidth(), h = image.getHeight();
                Image.Plane plane = image.getPlanes()[0];
                ByteBuffer buffer = plane.getBuffer();
                int rowStride = plane.getRowStride();
                int size = w * h * 4;

                byte[] target;
                synchronized (frameLock) {
                    target = pending != null ? pending : spare;
                    pending = null;
                    spare = null;
                }
                if (target == null || target.length < size) target = new byte[size];

                if (rowStride == w * 4) {
                    buffer.get(target, 0, Math.min(size, buffer.remaining()));
                } else {
                    for (int y = 0; y < h; y++) {
                        buffer.position(y * rowStride);
                        buffer.get(target, y * w * 4, Math.min(w * 4, buffer.remaining()));
                    }
                }
                synchronized (frameLock) {
                    pending = target;
                    pendingW = w;
                    pendingH = h;
                    frameLock.notifyAll();
                }
            } catch (Throwable t) {
                if (!closed) System.err.println("vrserver: image: " + t);
            } finally {
                if (image != null) image.close();
            }
        }

        private synchronized int displayId() {
            return display != null ? display.getDisplay().getDisplayId() : -1;
        }

        private void startApp(String component) {
            int id = displayId();
            if (id < 0) return;
            if (component.equals(currentApp)) return; // déjà ouverte sur l'écran virtuel
            currentApp = component;
            System.out.println("vrserver: ouverture de " + component);
            // -S : l'application est relancée, sinon Android la laisse sur l'écran du téléphone
            shell("am", "start", "-S", "--display", String.valueOf(id),
                    "-a", "android.intent.action.MAIN", "-c", "android.intent.category.LAUNCHER",
                    "-n", component);
        }

        // -------------------------------------------------------------- entrées

        private void touch(int action, float x, float y) {
            int id = displayId();
            if (id < 0) return;
            long now = SystemClock.uptimeMillis();
            int motionAction;
            if (action == 0) {
                touchDownTime = now;
                motionAction = MotionEvent.ACTION_DOWN;
            } else if (action == 1) {
                motionAction = MotionEvent.ACTION_UP;
            } else {
                motionAction = MotionEvent.ACTION_MOVE;
            }

            MotionEvent.PointerProperties props = new MotionEvent.PointerProperties();
            props.id = 0;
            props.toolType = MotionEvent.TOOL_TYPE_FINGER;
            MotionEvent.PointerCoords coords = new MotionEvent.PointerCoords();
            coords.x = x;
            coords.y = y;
            coords.pressure = motionAction == MotionEvent.ACTION_UP ? 0f : 1f;
            coords.size = 1f;

            MotionEvent event = MotionEvent.obtain(touchDownTime, now, motionAction, 1,
                    new MotionEvent.PointerProperties[] {props}, new MotionEvent.PointerCoords[] {coords},
                    0, 0, 1f, 1f, 0, 0, InputDevice.SOURCE_TOUCHSCREEN, 0);
            inject(event, id);
            event.recycle();
        }

        private void key(int code) {
            int id = displayId();
            if (id < 0) return;
            long now = SystemClock.uptimeMillis();
            inject(new KeyEvent(now, now, KeyEvent.ACTION_DOWN, code, 0, 0,
                    KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD), id);
            inject(new KeyEvent(now, now, KeyEvent.ACTION_UP, code, 0, 0,
                    KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD), id);
        }

        /** Glissement vertical au centre de l'écran (défilement). */
        private void swipe(final int direction) {
            final int w = width, h = height;
            new Thread(new Runnable() {
                @Override
                public void run() {
                    try {
                        float x = w * 0.5f;
                        float from = h * (direction > 0 ? 0.70f : 0.30f);
                        float to = h * (direction > 0 ? 0.30f : 0.70f);
                        touch(0, x, from);
                        for (int i = 1; i <= 12; i++) {
                            Thread.sleep(16);
                            touch(2, x, from + (to - from) * i / 12f);
                        }
                        Thread.sleep(60); // fin lente : pas d'élan trop fort
                        touch(1, x, to);
                    } catch (Exception ignored) {
                    }
                }
            }, "glissement").start();
        }
    }
}
