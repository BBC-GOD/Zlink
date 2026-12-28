package com.phonelink;

import android.content.Context;
import android.content.Intent;
import android.content.pm.ActivityInfo;
import android.content.pm.ApplicationInfo;
import android.content.pm.PackageManager;
import android.content.pm.ResolveInfo;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.drawable.Drawable;
import android.hardware.camera2.CameraCharacteristics;
import android.hardware.camera2.CameraManager;
import android.os.Looper;

import java.io.BufferedReader;
import java.io.ByteArrayOutputStream;
import java.io.DataOutputStream;
import java.io.FileDescriptor;
import java.io.FileOutputStream;
import java.io.InputStreamReader;
import java.io.PrintStream;
import java.lang.reflect.Constructor;
import java.lang.reflect.Field;
import java.util.List;

/**
 * Small helper that runs on the phone through app_process (shell user, no root, nothing is installed).
 *   apps            real app names for every launchable app
 *   icons p1 p2 ... real app icons as PNG
 *   torch           turns the flashlight on and keeps it on until stdin gets "off" or closes
 */
public class Helper {

    static Context context() throws Exception {
        try {
            return viaSystemMain();
        } catch (Throwable a) {
            try {
                return viaConstructor();
            } catch (Throwable b) {
                throw new Exception("no context: " + a + " / " + b);
            }
        }
    }

    static Context viaSystemMain() throws Exception {
        if (Looper.getMainLooper() == null) Looper.prepareMainLooper();
        Class<?> at = Class.forName("android.app.ActivityThread");
        Object t = at.getMethod("systemMain").invoke(null);
        return (Context) at.getMethod("getSystemContext").invoke(t);
    }

    static Context viaConstructor() throws Exception {
        if (Looper.getMainLooper() == null) Looper.prepareMainLooper();
        Class<?> at = Class.forName("android.app.ActivityThread");
        Constructor<?> c = at.getDeclaredConstructor();
        c.setAccessible(true);
        Object t = c.newInstance();
        Field f = at.getDeclaredField("sCurrentActivityThread");
        f.setAccessible(true);
        f.set(null, t);
        Field s = at.getDeclaredField("mSystemThread");
        s.setAccessible(true);
        s.setBoolean(t, true);
        return (Context) at.getMethod("getSystemContext").invoke(t);
    }

    static String clean(String s) {
        return s.replace('\t', ' ').replace('\n', ' ').replace('\r', ' ').trim();
    }

    static void apps() throws Exception {
        Context c = context();
        PackageManager pm = c.getPackageManager();
        Intent i = new Intent(Intent.ACTION_MAIN);
        i.addCategory(Intent.CATEGORY_LAUNCHER);
        List<ResolveInfo> list = pm.queryIntentActivities(i, 0);
        PrintStream out = new PrintStream(new FileOutputStream(FileDescriptor.out), false, "UTF-8");
        for (ResolveInfo r : list) {
            ActivityInfo a = r.activityInfo;
            if (a == null) continue;
            CharSequence lb = r.loadLabel(pm);
            boolean sys = (a.applicationInfo.flags & ApplicationInfo.FLAG_SYSTEM) != 0;
            out.println(a.packageName + "\t" + a.name + "\t" + clean(lb == null ? a.packageName : lb.toString()) + "\t" + (sys ? "s" : "u"));
        }
        out.flush();
    }

    static void icons(String[] pkgs) throws Exception {
        Context c = context();
        PackageManager pm = c.getPackageManager();
        DataOutputStream out = new DataOutputStream(new java.io.BufferedOutputStream(new FileOutputStream(FileDescriptor.out)));
        for (String p : pkgs) {
            byte[] png = new byte[0];
            try {
                Intent li = pm.getLaunchIntentForPackage(p);
                Drawable d = li != null ? pm.getActivityIcon(li) : pm.getApplicationIcon(p);
                int s = 144;
                Bitmap b = Bitmap.createBitmap(s, s, Bitmap.Config.ARGB_8888);
                Canvas cv = new Canvas(b);
                d.setBounds(0, 0, s, s);
                d.draw(cv);
                ByteArrayOutputStream bo = new ByteArrayOutputStream();
                b.compress(Bitmap.CompressFormat.PNG, 100, bo);
                png = bo.toByteArray();
            } catch (Throwable ignored) {
            }
            out.writeBytes(p + "\n");
            out.writeInt(png.length);
            out.write(png);
            out.flush();
        }
        out.flush();
    }

    static void torch() throws Exception {
        PrintStream out = new PrintStream(new FileOutputStream(FileDescriptor.out), true, "UTF-8");
        try {
            Context c = context();
            CameraManager mgr = (CameraManager) c.getSystemService("camera");
            String id = null;
            for (String cid : mgr.getCameraIdList()) {
                CameraCharacteristics ch = mgr.getCameraCharacteristics(cid);
                Boolean flash = ch.get(CameraCharacteristics.FLASH_INFO_AVAILABLE);
                Integer facing = ch.get(CameraCharacteristics.LENS_FACING);
                if (flash != null && flash && (facing == null || facing == CameraCharacteristics.LENS_FACING_BACK)) {
                    id = cid;
                    break;
                }
            }
            if (id == null) {
                out.println("err:this phone has no flashlight");
                return;
            }
            mgr.setTorchMode(id, true);
            out.println("ok");
            BufferedReader r = new BufferedReader(new InputStreamReader(System.in));
            String line;
            while ((line = r.readLine()) != null) {
                if (line.trim().equals("off")) break;
            }
            try {
                mgr.setTorchMode(id, false);
            } catch (Throwable ignored) {
            }
        } catch (Throwable t) {
            Throwable r = t.getCause() != null ? t.getCause() : t;
            out.println("err:" + clean(String.valueOf(r)));
        }
    }

    public static void main(String[] args) throws Exception {
        if (args.length == 0) return;
        String mode = args[0];
        if (mode.equals("apps")) apps();
        else if (mode.equals("icons")) {
            String[] p = new String[args.length - 1];
            System.arraycopy(args, 1, p, 0, p.length);
            icons(p);
        } else if (mode.equals("torch")) torch();
        System.exit(0);
    }
}
