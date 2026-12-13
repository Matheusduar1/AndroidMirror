package com.pulsemirror.agent;

import android.annotation.SuppressLint;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Context;
import android.hardware.input.InputManager;
import android.os.SystemClock;
import android.view.InputDevice;
import android.view.InputEvent;
import android.view.KeyCharacterMap;
import android.view.KeyEvent;
import android.view.MotionEvent;

import java.io.BufferedInputStream;
import java.io.DataInputStream;
import java.io.EOFException;
import java.io.IOException;
import java.io.InputStream;
import java.lang.reflect.InvocationTargetException;
import java.lang.reflect.Method;
import java.nio.charset.StandardCharsets;

@SuppressLint("PrivateApi,DiscouragedPrivateApi")
public final class DeviceInputInjector {

    private static final int CMD_TOUCH = 0x10;
    private static final int CMD_SCROLL = 0x11;
    private static final int CMD_KEY = 0x12;
    private static final int CMD_TEXT = 0x13;
    private static final int CMD_REQUEST_IDR = 0x14;

    private static final int INJECT_ASYNC = 0;

    private final InputManager inputManager;
    private final Method injectInputEventMethod;
    private final Method setDisplayIdMethod;
    private final KeyCharacterMap charMap = KeyCharacterMap.load(KeyCharacterMap.VIRTUAL_KEYBOARD);
    private final H264ScreenEncoder videoEncoder;
    private final FrameChannelWriter writer;

    private long touchDownTime;
    private long lastPermWarnMs;

    public DeviceInputInjector(H264ScreenEncoder videoEncoder, FrameChannelWriter writer) throws Exception {
        this.videoEncoder = videoEncoder;
        this.writer = writer;
        this.inputManager = (InputManager) ShellRuntimeBridge.shellContext().getSystemService(Context.INPUT_SERVICE);
        this.injectInputEventMethod = InputManager.class.getMethod("injectInputEvent", InputEvent.class, int.class);
        Method setDisplayId = null;
        try {
            setDisplayId = InputEvent.class.getMethod("setDisplayId", int.class);
        } catch (NoSuchMethodException ignored) {
        }
        this.setDisplayIdMethod = setDisplayId;
    }

    public void runLoop(InputStream rawIn) throws IOException {
        DataInputStream in = new DataInputStream(new BufferedInputStream(rawIn, 16384));
        while (true) {
            int cmd;
            try {
                cmd = in.readUnsignedByte();
            } catch (EOFException e) {
                break;
            }

            switch (cmd) {
                case CMD_TOUCH: {
                    int actionType = in.readUnsignedByte();
                    int x = in.readInt();
                    int y = in.readInt();
                    int viewW = in.readUnsignedShort();
                    int viewH = in.readUnsignedShort();
                    handleTouch(actionType, x, y, viewW, viewH);
                    break;
                }
                case CMD_SCROLL: {
                    int x = in.readInt();
                    int y = in.readInt();
                    int viewW = in.readUnsignedShort();
                    int viewH = in.readUnsignedShort();
                    float vScroll = in.readFloat();
                    float hScroll = in.readFloat();
                    handleScroll(x, y, viewW, viewH, vScroll, hScroll);
                    break;
                }
                case CMD_KEY: {
                    int actionType = in.readUnsignedByte();
                    int keyCode = in.readInt();
                    int metaState = in.readInt();
                    handleKey(actionType, keyCode, metaState);
                    break;
                }
                case CMD_TEXT: {
                    int len = in.readUnsignedShort();
                    byte[] bytes = new byte[len];
                    in.readFully(bytes);
                    String text = new String(bytes, StandardCharsets.UTF_8);
                    handleText(text);
                    break;
                }
                case CMD_REQUEST_IDR: {
                    videoEncoder.requestSyncFrame();
                    break;
                }
                default:
                    return;
            }
        }
    }

    private void handleTouch(int actionType, int x, int y, int viewW, int viewH) {
        if (viewW <= 0 || viewH <= 0) {
            return;
        }
        float px = clamp((float) x * videoEncoder.getPhysWidth() / viewW, 0, videoEncoder.getPhysWidth() - 1);
        float py = clamp((float) y * videoEncoder.getPhysHeight() / viewH, 0, videoEncoder.getPhysHeight() - 1);

        long now = SystemClock.uptimeMillis();
        int action;
        float pressure;
        if (actionType == 0) {
            touchDownTime = now;
            action = MotionEvent.ACTION_DOWN;
            pressure = 1.0f;
        } else if (actionType == 1) {
            action = MotionEvent.ACTION_UP;
            pressure = 0.0f;
        } else {
            action = MotionEvent.ACTION_MOVE;
            pressure = 1.0f;
        }

        MotionEvent.PointerProperties[] props = new MotionEvent.PointerProperties[1];
        props[0] = new MotionEvent.PointerProperties();
        props[0].id = 0;
        props[0].toolType = MotionEvent.TOOL_TYPE_FINGER;

        MotionEvent.PointerCoords[] coords = new MotionEvent.PointerCoords[1];
        coords[0] = new MotionEvent.PointerCoords();
        coords[0].x = px;
        coords[0].y = py;
        coords[0].pressure = pressure;
        coords[0].size = 1.0f;

        MotionEvent event = MotionEvent.obtain(
                touchDownTime, now, action, 1, props, coords,
                0, 0, 1.0f, 1.0f, 0, 0, InputDevice.SOURCE_TOUCHSCREEN, 0);
        inject(event);
        event.recycle();
    }

    private void handleScroll(int x, int y, int viewW, int viewH, float vScroll, float hScroll) {
        if (viewW <= 0 || viewH <= 0) {
            return;
        }
        float px = clamp((float) x * videoEncoder.getPhysWidth() / viewW, 0, videoEncoder.getPhysWidth() - 1);
        float py = clamp((float) y * videoEncoder.getPhysHeight() / viewH, 0, videoEncoder.getPhysHeight() - 1);
        long now = SystemClock.uptimeMillis();

        MotionEvent.PointerProperties[] props = new MotionEvent.PointerProperties[1];
        props[0] = new MotionEvent.PointerProperties();
        props[0].id = 0;
        props[0].toolType = MotionEvent.TOOL_TYPE_MOUSE;

        MotionEvent.PointerCoords[] coords = new MotionEvent.PointerCoords[1];
        coords[0] = new MotionEvent.PointerCoords();
        coords[0].x = px;
        coords[0].y = py;
        coords[0].setAxisValue(MotionEvent.AXIS_VSCROLL, vScroll);
        coords[0].setAxisValue(MotionEvent.AXIS_HSCROLL, hScroll);

        MotionEvent event = MotionEvent.obtain(
                now, now, MotionEvent.ACTION_SCROLL, 1, props, coords,
                0, 0, 1.0f, 1.0f, 0, 0, InputDevice.SOURCE_MOUSE, 0);
        inject(event);
        event.recycle();
    }

    private void handleKey(int actionType, int keyCode, int metaState) {
        long now = SystemClock.uptimeMillis();
        if (actionType == 0 || actionType == 2) {
            KeyEvent down = new KeyEvent(now, now, KeyEvent.ACTION_DOWN, keyCode, 0, metaState,
                    KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD);
            inject(down);
        }
        if (actionType == 1 || actionType == 2) {
            KeyEvent up = new KeyEvent(now, now, KeyEvent.ACTION_UP, keyCode, 0, metaState,
                    KeyCharacterMap.VIRTUAL_KEYBOARD, 0, 0, InputDevice.SOURCE_KEYBOARD);
            inject(up);
        }
    }

    private void handleText(String text) {
        if (text == null || text.isEmpty()) {
            return;
        }
        KeyEvent[] events = charMap.getEvents(text.toCharArray());
        if (events != null) {
            for (KeyEvent event : events) {
                inject(event);
            }
            return;
        }
        try {
            ClipboardManager cm = (ClipboardManager) ShellRuntimeBridge.shellContext().getSystemService(Context.CLIPBOARD_SERVICE);
            if (cm != null) {
                cm.setPrimaryClip(ClipData.newPlainText(null, text));
                handleKey(2, KeyEvent.KEYCODE_PASTE, 0);
            }
        } catch (Throwable ignored) {
        }
    }

    private void inject(InputEvent event) {
        try {
            if (setDisplayIdMethod != null) {
                setDisplayIdMethod.invoke(event, 0);
            }
            injectInputEventMethod.invoke(inputManager, event, INJECT_ASYNC);
        } catch (InvocationTargetException e) {
            Throwable cause = e.getCause();
            if (cause instanceof SecurityException && cause.getMessage() != null
                    && cause.getMessage().contains("INJECT_EVENTS")) {
                long now = System.currentTimeMillis();
                if (now - lastPermWarnMs > 5000) {
                    lastPermWarnMs = now;
                    writer.writeWarn("Toque bloqueado pela ROM: ative 'Depuracao USB (Configuracoes de seguranca)' nas Opcoes do Desenvolvedor.");
                }
            }
        } catch (Throwable ignored) {
        }
    }

    private static float clamp(float val, float min, float max) {
        return Math.max(min, Math.min(max, val));
    }
}
