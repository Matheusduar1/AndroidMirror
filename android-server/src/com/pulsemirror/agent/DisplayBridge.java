package com.pulsemirror.agent;

import android.annotation.SuppressLint;
import android.graphics.Rect;
import android.hardware.display.VirtualDisplay;
import android.os.Build;
import android.os.IBinder;
import android.view.Surface;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.lang.reflect.Method;
import java.util.regex.Matcher;
import java.util.regex.Pattern;

@SuppressLint("PrivateApi,DiscouragedPrivateApi")
public final class DisplayBridge {

    public static final class DisplayMetricsInfo {
        public final int width;
        public final int height;
        public final int rotation;
        public final int layerStack;
        public final int dpi;

        public DisplayMetricsInfo(int width, int height, int rotation, int layerStack, int dpi) {
            this.width = width;
            this.height = height;
            this.rotation = rotation;
            this.layerStack = layerStack;
            this.dpi = dpi;
        }
    }

    public static final class MirrorSurfaceHandle {
        private final VirtualDisplay virtualDisplay;
        private final IBinder surfaceControlToken;

        private MirrorSurfaceHandle(VirtualDisplay virtualDisplay, IBinder surfaceControlToken) {
            this.virtualDisplay = virtualDisplay;
            this.surfaceControlToken = surfaceControlToken;
        }

        public void release() {
            if (virtualDisplay != null) {
                try {
                    virtualDisplay.release();
                } catch (Throwable ignored) {
                }
            }
            if (surfaceControlToken != null) {
                try {
                    Class<?> sc = Class.forName("android.view.SurfaceControl");
                    sc.getMethod("destroyDisplay", IBinder.class).invoke(null, surfaceControlToken);
                } catch (Throwable ignored) {
                }
            }
        }
    }

    private static final Object DISPLAY_MANAGER_GLOBAL;
    private static final Method GET_DISPLAY_INFO_METHOD;

    static {
        try {
            Class<?> dmgClass = Class.forName("android.hardware.display.DisplayManagerGlobal");
            DISPLAY_MANAGER_GLOBAL = dmgClass.getDeclaredMethod("getInstance").invoke(null);
            GET_DISPLAY_INFO_METHOD = dmgClass.getMethod("getDisplayInfo", int.class);
        } catch (Exception e) {
            throw new AssertionError("Cannot initialize DisplayManagerGlobal", e);
        }
    }

    private DisplayBridge() {
    }

    public static DisplayMetricsInfo queryDisplay(int displayId) {
        try {
            Object info = GET_DISPLAY_INFO_METHOD.invoke(DISPLAY_MANAGER_GLOBAL, displayId);
            if (info == null) {
                DisplayMetricsInfo fallback = parseDumpsysDisplay(displayId);
                if (fallback != null) {
                    return fallback;
                }
                throw new IllegalStateException("Display " + displayId + " not found");
            }
            Class<?> cls = info.getClass();
            int width = cls.getDeclaredField("logicalWidth").getInt(info);
            int height = cls.getDeclaredField("logicalHeight").getInt(info);
            int rotation = cls.getDeclaredField("rotation").getInt(info);
            int layerStack = cls.getDeclaredField("layerStack").getInt(info);
            int dpi = cls.getDeclaredField("logicalDensityDpi").getInt(info);
            return new DisplayMetricsInfo(width, height, rotation, layerStack, dpi);
        } catch (ReflectiveOperationException e) {
            DisplayMetricsInfo fallback = parseDumpsysDisplay(displayId);
            if (fallback != null) {
                return fallback;
            }
            throw new IllegalStateException("Failed to query DisplayInfo", e);
        }
    }

    private static DisplayMetricsInfo parseDumpsysDisplay(int displayId) {
        try {
            Process proc = new ProcessBuilder("dumpsys", "display").start();
            StringBuilder sb = new StringBuilder();
            try (BufferedReader reader = new BufferedReader(new InputStreamReader(proc.getInputStream()))) {
                String line;
                while ((line = reader.readLine()) != null) {
                    sb.append(line).append('\n');
                }
            }
            Pattern regex = Pattern.compile(
                    "^    mOverrideDisplayInfo=DisplayInfo\\{\".*?, displayId " + displayId + ".*?, real ([0-9]+) x ([0-9]+).*?, "
                            + "rotation ([0-9]+).*?, density ([0-9]+).*?, layerStack ([0-9]+)",
                    Pattern.MULTILINE);
            Matcher m = regex.matcher(sb.toString());
            if (!m.find()) {
                return null;
            }
            return new DisplayMetricsInfo(
                    Integer.parseInt(m.group(1)),
                    Integer.parseInt(m.group(2)),
                    Integer.parseInt(m.group(3)),
                    Integer.parseInt(m.group(5)),
                    Integer.parseInt(m.group(4)));
        } catch (Throwable ignored) {
            return null;
        }
    }

    public static MirrorSurfaceHandle attachMirrorSurface(
            String name,
            int width,
            int height,
            int displayId,
            Surface surface,
            DisplayMetricsInfo info
    ) throws Exception {
        try {
            Method createVd = android.hardware.display.DisplayManager.class.getMethod(
                    "createVirtualDisplay", String.class, int.class, int.class, int.class, Surface.class);
            VirtualDisplay vd = (VirtualDisplay) createVd.invoke(null, name, width, height, displayId, surface);
            if (vd != null) {
                return new MirrorSurfaceHandle(vd, null);
            }
        } catch (Throwable ignored) {
            // Fallback to SurfaceControl on older Android versions
        }

        Class<?> sc = Class.forName("android.view.SurfaceControl");
        boolean secure = Build.VERSION.SDK_INT < 30 || (Build.VERSION.SDK_INT == 30 && !"S".equals(Build.VERSION.CODENAME));
        IBinder token = (IBinder) sc.getMethod("createDisplay", String.class, boolean.class).invoke(null, name, secure);

        Rect deviceRect = new Rect(0, 0, info.width, info.height);
        Rect displayRect = new Rect(0, 0, width, height);

        sc.getMethod("openTransaction").invoke(null);
        try {
            sc.getMethod("setDisplaySurface", IBinder.class, Surface.class).invoke(null, token, surface);
            sc.getMethod("setDisplayProjection", IBinder.class, int.class, Rect.class, Rect.class)
                    .invoke(null, token, 0, deviceRect, displayRect);
            sc.getMethod("setDisplayLayerStack", IBinder.class, int.class).invoke(null, token, info.layerStack);
        } finally {
            sc.getMethod("closeTransaction").invoke(null);
        }

        return new MirrorSurfaceHandle(null, token);
    }
}
