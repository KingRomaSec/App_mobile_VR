package com.vrkiosk;

import android.content.ContentResolver;
import android.content.Context;
import android.content.pm.PackageManager;
import android.net.nsd.NsdManager;
import android.net.nsd.NsdServiceInfo;
import android.os.Build;
import android.provider.Settings;
import android.util.Base64;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;

import java.io.DataInputStream;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.InputStream;
import java.io.OutputStream;
import java.math.BigInteger;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.NetworkInterface;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.security.KeyFactory;
import java.security.KeyPair;
import java.security.KeyPairGenerator;
import java.security.Principal;
import java.security.PrivateKey;
import java.security.SecureRandom;
import java.security.Signature;
import java.security.cert.CertificateFactory;
import java.security.cert.X509Certificate;
import java.security.interfaces.RSAPrivateCrtKey;
import java.security.spec.PKCS8EncodedKeySpec;
import java.security.spec.RSAPublicKeySpec;
import java.util.Collections;
import java.util.concurrent.atomic.AtomicInteger;

import javax.crypto.Cipher;
import javax.net.ssl.KeyManager;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLEngine;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509ExtendedKeyManager;
import javax.net.ssl.X509TrustManager;

/**
 * Démarre le service d'écran virtuel (VRServer) sans PC : l'application se connecte au démon ADB
 * du téléphone (ADB par réseau, port 5555, activé une fois avec "adb tcpip 5555") et lui demande
 * de lancer le service avec les droits du shell. La connexion reste ouverte tant que le service tourne.
 *
 * Client ADB minimal : CNXN, AUTH (signature RSA puis clé publique), OPEN "shell:", WRTE/OKAY/CLSE.
 * À la première connexion, Android affiche « Autoriser le débogage ? » : cocher « Toujours autoriser ».
 *
 * Après un redémarrage du téléphone, le port 5555 est refermé par Android. Si l'application a reçu la
 * permission WRITE_SECURE_SETTINGS (accordée une fois par tools/start-vr-server.sh), elle le rouvre
 * seule : elle active le « Débogage sans fil » (Android 11+, Wi-Fi connecté), s'y connecte en TLS avec
 * sa clé déjà autorisée, demande "tcpip:5555" puis remet le réglage dans son état précédent.
 */
public final class AdbStarter {

    private static final int ADB_PORT = 5555;
    private static final int A_CNXN = 0x4e584e43, A_AUTH = 0x48545541, A_OPEN = 0x4e45504f,
            A_OKAY = 0x59414b4f, A_CLSE = 0x45534c43, A_WRTE = 0x45545257, A_STLS = 0x534c5453;
    private static final String SECURE_SETTINGS = "android.permission.WRITE_SECURE_SETTINGS";
    private static final String TLS_SERVICE = "_adb-tls-connect._tcp";
    private static final byte[] SHA1_PREFIX = {
            0x30, 0x21, 0x30, 0x09, 0x06, 0x05, 0x2b, 0x0e, 0x03, 0x02, 0x1a, 0x05, 0x00, 0x04, 0x14};

    /** "", "connecting", "waiting-auth", "refused", "started" ou "error". */
    private static volatile String status = "";
    private static volatile boolean running;
    /** Pourquoi le port 5555 n'a pas pu être rouvert : "", "permission", "android", "wifi" ou "key". */
    private static volatile String detail = "";
    private static long nextReopen;

    private AdbStarter() {}

    public static String detail() {
        return detail;
    }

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
                Context app = context.getApplicationContext();
                try {
                    try {
                        status = launch(app);
                    } catch (java.net.ConnectException e) {
                        // Port 5555 fermé (téléphone redémarré) : on tente de le rouvrir sans PC
                        if (!reopenTcpPort(app)) {
                            status = "refused";
                            return;
                        }
                        status = "connecting";
                        for (int i = 0; ; i++) {
                            Thread.sleep(1500); // le démon ADB redémarre
                            try {
                                status = launch(app);
                                break;
                            } catch (java.net.ConnectException retry) {
                                if (i >= 4) throw retry;
                            }
                        }
                    }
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

    // ------------------------------------------------------------------ réouverture du port 5555 sans PC

    /** Rouvre ADB par réseau (port 5555) en passant par le « Débogage sans fil ». Retourne true si demandé. */
    private static boolean reopenTcpPort(Context context) {
        if (Build.VERSION.SDK_INT < 30) {
            detail = "android";
            return false;
        }
        if (context.checkSelfPermission(SECURE_SETTINGS) != PackageManager.PERMISSION_GRANTED) {
            detail = "permission";
            return false;
        }
        long now = android.os.SystemClock.elapsedRealtime();
        if (now < nextReopen) return false;
        nextReopen = now + 15000;

        ContentResolver resolver = context.getContentResolver();
        int wifiBefore = Settings.Global.getInt(resolver, "adb_wifi_enabled", 0);
        boolean done = false;
        try {
            if (Settings.Global.getInt(resolver, Settings.Global.ADB_ENABLED, 0) != 1) {
                Settings.Global.putInt(resolver, Settings.Global.ADB_ENABLED, 1);
            }
            // La clé de l'application ne doit pas expirer après 7 jours sans utilisation
            Settings.Global.putLong(resolver, "adb_allowed_connection_time", 0L);
            if (wifiBefore != 1) Settings.Global.putInt(resolver, "adb_wifi_enabled", 1);

            int port = findTlsPort(context, resolver);
            if (port <= 0) {
                // Pas de Wi-Fi, ou réseau pas encore accepté (Android affiche alors une demande)
                detail = "wifi";
                android.util.Log.w("VRKiosk", "débogage sans fil indisponible (Wi-Fi ?)");
                return false;
            }
            KeyPair keys = loadOrCreateKey(new File(context.getFilesDir(), "adbkey"));
            tcpipOverTls(port, keys);
            detail = "";
            done = true;
            android.util.Log.i("VRKiosk", "ADB par réseau rouvert (port " + ADB_PORT + ")");
            return true;
        } catch (Exception e) {
            detail = "key";
            android.util.Log.w("VRKiosk", "réouverture d'ADB par réseau : " + e);
            return false;
        } finally {
            // Le débogage sans fil ne sert qu'à rouvrir le port : on le remet comme il était.
            // (S'il attend une réponse de l'utilisateur pour ce réseau Wi-Fi, on n'y touche pas.)
            if (done && wifiBefore != 1) {
                try {
                    Thread.sleep(1500);
                    Settings.Global.putInt(resolver, "adb_wifi_enabled", 0);
                } catch (Exception ignored) {
                }
            }
        }
    }

    /** Port TLS du débogage sans fil de CE téléphone (annoncé en mDNS), ou 0 s'il ne démarre pas. */
    private static int findTlsPort(Context context, final ContentResolver resolver) throws Exception {
        final AtomicInteger found = new AtomicInteger();
        final NsdManager nsd = (NsdManager) context.getSystemService(Context.NSD_SERVICE);
        NsdManager.DiscoveryListener listener = new NsdManager.DiscoveryListener() {
            @Override public void onStartDiscoveryFailed(String type, int error) {}
            @Override public void onStopDiscoveryFailed(String type, int error) {}
            @Override public void onDiscoveryStarted(String type) {}
            @Override public void onDiscoveryStopped(String type) {}
            @Override public void onServiceLost(NsdServiceInfo info) {}

            @Override
            public void onServiceFound(NsdServiceInfo info) {
                try {
                    nsd.resolveService(info, new NsdManager.ResolveListener() {
                        @Override public void onResolveFailed(NsdServiceInfo i, int error) {}

                        @Override
                        public void onServiceResolved(NsdServiceInfo i) {
                            // D'autres appareils du réseau peuvent annoncer le même service
                            if (isLocalAddress(i.getHost()) && i.getPort() > 0) found.set(i.getPort());
                        }
                    });
                } catch (Exception ignored) {
                }
            }
        };
        nsd.discoverServices(TLS_SERVICE, NsdManager.PROTOCOL_DNS_SD, listener);
        try {
            for (int i = 0; i < 40 && found.get() == 0; i++) {
                Thread.sleep(250);
                // Android remet le réglage à 0 s'il refuse (pas de Wi-Fi, réseau non accepté)
                if (i >= 8 && Settings.Global.getInt(resolver, "adb_wifi_enabled", 0) != 1) break;
            }
        } finally {
            try {
                nsd.stopServiceDiscovery(listener);
            } catch (Exception ignored) {
            }
        }
        return found.get();
    }

    private static boolean isLocalAddress(InetAddress address) {
        if (address == null) return false;
        if (address.isLoopbackAddress()) return true;
        try {
            for (NetworkInterface nif : Collections.list(NetworkInterface.getNetworkInterfaces())) {
                for (InetAddress local : Collections.list(nif.getInetAddresses())) {
                    if (java.util.Arrays.equals(local.getAddress(), address.getAddress())) return true;
                }
            }
        } catch (Exception ignored) {
        }
        return false;
    }

    /** Connexion ADB chiffrée (TLS 1.3, certificat client = clé de l'application) puis service "tcpip:5555". */
    private static void tcpipOverTls(int port, final KeyPair keys) throws Exception {
        final X509Certificate cert = selfSignedCertificate(keys);
        Socket raw = new Socket();
        try {
            raw.setTcpNoDelay(true);
            raw.connect(new InetSocketAddress(InetAddress.getByName("127.0.0.1"), port), 1500);
            raw.setSoTimeout(8000);
            DataInputStream in = new DataInputStream(raw.getInputStream());
            OutputStream out = raw.getOutputStream();

            send(out, A_CNXN, 0x01000001, 1 << 18, "host::\0".getBytes(StandardCharsets.UTF_8));
            int[] head = new int[3];
            readMessage(in, head);
            if (head[0] != A_STLS) throw new IllegalStateException("réponse ADB inattendue " + head[0]);
            send(out, A_STLS, 0x01000000, 0, new byte[0]);

            KeyManager keyManager = new X509ExtendedKeyManager() {
                @Override public String[] getClientAliases(String type, Principal[] issuers) { return new String[] {"adb"}; }
                @Override public String chooseClientAlias(String[] types, Principal[] issuers, Socket s) { return "adb"; }
                @Override public String chooseEngineClientAlias(String[] types, Principal[] issuers, SSLEngine e) { return "adb"; }
                @Override public String[] getServerAliases(String type, Principal[] issuers) { return null; }
                @Override public String chooseServerAlias(String type, Principal[] issuers, Socket s) { return null; }
                @Override public X509Certificate[] getCertificateChain(String alias) { return new X509Certificate[] {cert}; }
                @Override public PrivateKey getPrivateKey(String alias) { return keys.getPrivate(); }
            };
            // Le démon local présente un certificat auto-signé : rien à vérifier (connexion à 127.0.0.1)
            TrustManager trustAll = new X509TrustManager() {
                @Override public void checkClientTrusted(X509Certificate[] chain, String type) {}
                @Override public void checkServerTrusted(X509Certificate[] chain, String type) {}
                @Override public X509Certificate[] getAcceptedIssuers() { return new X509Certificate[0]; }
            };
            SSLContext tlsContext = SSLContext.getInstance("TLSv1.3");
            tlsContext.init(new KeyManager[] {keyManager}, new TrustManager[] {trustAll}, new SecureRandom());
            SSLSocket tls = (SSLSocket) tlsContext.getSocketFactory().createSocket(raw, "127.0.0.1", port, true);
            tls.setUseClientMode(true);
            tls.startHandshake();
            in = new DataInputStream(tls.getInputStream());
            out = tls.getOutputStream();

            // Clé inconnue du téléphone : le démon coupe ici (exception) ; sinon il répond CNXN
            byte[] data = readMessage(in, head);
            if (head[0] != A_CNXN) throw new IllegalStateException("connexion ADB refusée " + head[0]);
            send(out, A_OPEN, 1, 0, ("tcpip:" + ADB_PORT + "\0").getBytes(StandardCharsets.UTF_8));
            try {
                while (true) {
                    data = readMessage(in, head);
                    if (head[0] == A_WRTE) {
                        android.util.Log.i("VRKiosk", new String(data, StandardCharsets.UTF_8).trim());
                        break;
                    }
                    if (head[0] == A_CLSE) break;
                }
            } catch (java.io.IOException restarted) {
                // Le démon redémarre aussitôt en mode réseau : la coupure est attendue
            }
        } finally {
            try {
                raw.close();
            } catch (Exception ignored) {
            }
        }
    }

    /** Lit un message ADB : head = {commande, arg0, arg1}, retourne les données. */
    private static byte[] readMessage(DataInputStream in, int[] head) throws Exception {
        byte[] raw = new byte[24];
        in.readFully(raw);
        ByteBuffer h = ByteBuffer.wrap(raw).order(ByteOrder.LITTLE_ENDIAN);
        head[0] = h.getInt();
        head[1] = h.getInt();
        head[2] = h.getInt();
        int length = h.getInt();
        if (length < 0 || length > (1 << 20)) throw new IllegalStateException("message ADB invalide");
        byte[] data = new byte[length];
        in.readFully(data);
        return data;
    }

    /** Certificat X.509 auto-signé (v1, SHA256withRSA) autour de la clé ADB de l'application. */
    private static X509Certificate selfSignedCertificate(KeyPair keys) throws Exception {
        byte[] algorithm = der(0x30,
                der(0x06, new byte[] {0x2a, (byte) 0x86, 0x48, (byte) 0x86, (byte) 0xf7, 0x0d, 0x01, 0x01, 0x0b}),
                der(0x05));
        byte[] name = der(0x30, der(0x31, der(0x30,
                der(0x06, new byte[] {0x55, 0x04, 0x03}),
                der(0x0c, "vrkiosk".getBytes(StandardCharsets.UTF_8)))));
        byte[] validity = der(0x30,
                der(0x17, "200101000000Z".getBytes(StandardCharsets.US_ASCII)),
                der(0x17, "491231235959Z".getBytes(StandardCharsets.US_ASCII)));
        byte[] tbs = der(0x30, der(0x02, new byte[] {1}), algorithm, name, validity, name,
                keys.getPublic().getEncoded());

        Signature signer = Signature.getInstance("SHA256withRSA");
        signer.initSign(keys.getPrivate());
        signer.update(tbs);
        byte[] signature = signer.sign();
        byte[] bits = new byte[signature.length + 1];
        System.arraycopy(signature, 0, bits, 1, signature.length);

        byte[] certificate = der(0x30, tbs, algorithm, der(0x03, bits));
        return (X509Certificate) CertificateFactory.getInstance("X.509")
                .generateCertificate(new ByteArrayInputStream(certificate));
    }

    private static byte[] der(int tag, byte[]... parts) {
        int length = 0;
        for (byte[] part : parts) length += part.length;
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        out.write(tag);
        if (length < 0x80) {
            out.write(length);
        } else if (length < 0x100) {
            out.write(0x81);
            out.write(length);
        } else {
            out.write(0x82);
            out.write(length >> 8);
            out.write(length & 0xff);
        }
        for (byte[] part : parts) out.write(part, 0, part.length);
        return out.toByteArray();
    }

    // ------------------------------------------------------------------ lancement du service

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
