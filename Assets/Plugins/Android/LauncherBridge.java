package com.vrkiosk;

import android.app.Activity;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.content.pm.ResolveInfo;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.drawable.Drawable;
import android.provider.Settings;

import com.unity3d.player.UnityPlayer;

import org.json.JSONArray;
import org.json.JSONObject;

import java.io.File;
import java.io.FileOutputStream;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.List;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 * Écran d'accueil VR : liste des applications installées, icônes, lancement,
 * et détection de l'appui sur le bouton Home.
 */
public final class LauncherBridge {

    private static final ExecutorService ICON_EXECUTOR = Executors.newSingleThreadExecutor();
    private static final String HANDLED_EXTRA = "vrkiosk.handled";

    private LauncherBridge() {}

    private static Intent launcherIntent() {
        Intent intent = new Intent(Intent.ACTION_MAIN);
        intent.addCategory(Intent.CATEGORY_LAUNCHER);
        return intent;
    }

    /** Retourne {"items":[{name,pkg,activity}, ...]} : les applications du tiroir, triées par nom. */
    public static String queryApps(Context context) {
        JSONArray items = new JSONArray();
        try {
            final PackageManager pm = context.getPackageManager();
            List<ResolveInfo> infos = pm.queryIntentActivities(launcherIntent(), 0);
            List<String[]> apps = new ArrayList<>();
            for (ResolveInfo info : infos) {
                if (info.activityInfo == null) continue;
                String pkg = info.activityInfo.packageName;
                if (context.getPackageName().equals(pkg)) continue;
                CharSequence label = info.loadLabel(pm);
                apps.add(new String[] {label != null ? label.toString() : pkg, pkg, info.activityInfo.name});
            }
            Collections.sort(apps, new Comparator<String[]>() {
                @Override
                public int compare(String[] a, String[] b) {
                    return a[0].compareToIgnoreCase(b[0]);
                }
            });
            for (String[] app : apps) {
                JSONObject item = new JSONObject();
                item.put("name", app[0]);
                item.put("pkg", app[1]);
                item.put("activity", app[2]);
                items.put(item);
            }
        } catch (Exception e) {
            android.util.Log.w("VRKiosk", "queryApps: " + e);
        }
        try {
            JSONObject root = new JSONObject();
            root.put("items", items);
            return root.toString();
        } catch (Exception e) {
            return "{\"items\":[]}";
        }
    }

    /** Écrit l'icône de l'application (PNG 144 px) puis appelle UnitySendMessage(go, method, "clé|chemin"). */
    public static void requestIcon(final Context context, final String pkg, final String activityName,
                                   final String outPath, final String gameObject, final String method) {
        ICON_EXECUTOR.execute(new Runnable() {
            @Override
            public void run() {
                String result = "";
                try {
                    File out = new File(outPath);
                    if (out.exists() && out.length() > 0) {
                        result = outPath;
                    } else {
                        PackageManager pm = context.getPackageManager();
                        Drawable drawable;
                        try {
                            drawable = pm.getActivityIcon(new ComponentName(pkg, activityName));
                        } catch (Exception e) {
                            drawable = pm.getApplicationIcon(pkg);
                        }
                        Bitmap bitmap = Bitmap.createBitmap(144, 144, Bitmap.Config.ARGB_8888);
                        Canvas canvas = new Canvas(bitmap);
                        drawable.setBounds(0, 0, 144, 144);
                        drawable.draw(canvas);
                        File parent = out.getParentFile();
                        if (parent != null) parent.mkdirs();
                        try (FileOutputStream fos = new FileOutputStream(out)) {
                            bitmap.compress(Bitmap.CompressFormat.PNG, 100, fos);
                        }
                        result = outPath;
                    }
                } catch (Exception e) {
                    android.util.Log.w("VRKiosk", "icon " + pkg + ": " + e);
                }
                UnityPlayer.UnitySendMessage(gameObject, method, pkg + "/" + activityName + "|" + result);
            }
        });
    }

    /** Ouvre une application. Retourne false si le lancement a échoué. */
    public static boolean launchApp(Activity activity, String pkg, String activityName) {
        try {
            Intent intent = launcherIntent();
            intent.setComponent(new ComponentName(pkg, activityName));
            intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_RESET_TASK_IF_NEEDED);
            activity.startActivity(intent);
            return true;
        } catch (Exception e) {
            android.util.Log.w("VRKiosk", "launchApp " + pkg + ": " + e);
            return false;
        }
    }

    /** true si cette application est l'écran d'accueil par défaut du téléphone. */
    public static boolean isDefaultHome(Context context) {
        try {
            Intent intent = new Intent(Intent.ACTION_MAIN);
            intent.addCategory(Intent.CATEGORY_HOME);
            ResolveInfo info = context.getPackageManager().resolveActivity(intent, PackageManager.MATCH_DEFAULT_ONLY);
            return info != null && info.activityInfo != null
                    && context.getPackageName().equals(info.activityInfo.packageName);
        } catch (Exception e) {
            return false;
        }
    }

    /** Ouvre le réglage Android « Application d'écran d'accueil » (choisir ou retirer cette application). */
    public static void openHomeSettings(final Activity activity) {
        activity.runOnUiThread(new Runnable() {
            @Override
            public void run() {
                try {
                    activity.startActivity(new Intent(Settings.ACTION_HOME_SETTINGS));
                } catch (Exception e) {
                    try {
                        activity.startActivity(new Intent(Settings.ACTION_MANAGE_DEFAULT_APPS_SETTINGS));
                    } catch (Exception ignored) {
                    }
                }
            }
        });
    }

    /**
     * true une seule fois par appui sur le bouton Home (nouvel intent HOME reçu par l'activité) :
     * l'application doit alors revenir à son menu principal.
     */
    public static boolean consumeHomeIntent(Activity activity) {
        try {
            Intent intent = activity.getIntent();
            if (intent == null || !intent.hasCategory(Intent.CATEGORY_HOME)) return false;
            if (intent.getBooleanExtra(HANDLED_EXTRA, false)) return false;
            intent.putExtra(HANDLED_EXTRA, true);
            return true;
        } catch (Exception e) {
            return false;
        }
    }
}
