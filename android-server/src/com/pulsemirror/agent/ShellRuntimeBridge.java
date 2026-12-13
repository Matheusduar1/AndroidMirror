package com.pulsemirror.agent;

import android.annotation.SuppressLint;
import android.app.Application;
import android.app.Instrumentation;
import android.content.AttributionSource;
import android.content.Context;
import android.content.ContextWrapper;
import android.content.pm.ApplicationInfo;
import android.media.AudioAttributes;
import android.media.AudioManager;
import android.media.AudioRecord;
import android.os.Build;
import android.os.Looper;
import android.os.Parcel;
import android.os.Process;

import java.lang.ref.WeakReference;
import java.lang.reflect.Constructor;
import java.lang.reflect.Field;
import java.lang.reflect.Method;

@SuppressLint("PrivateApi,BlockedPrivateApi,SoonBlockedPrivateApi,DiscouragedPrivateApi")
public final class ShellRuntimeBridge {

    public static final String SHELL_PACKAGE = "com.android.shell";

    private static final Class<?> ACTIVITY_THREAD_CLASS;
    private static final Object ACTIVITY_THREAD;
    private static ShellContext shellContextInstance;

    static {
        try {
            ACTIVITY_THREAD_CLASS = Class.forName("android.app.ActivityThread");
            Constructor<?> ctor = ACTIVITY_THREAD_CLASS.getDeclaredConstructor();
            ctor.setAccessible(true);
            ACTIVITY_THREAD = ctor.newInstance();

            Field currentThreadField = ACTIVITY_THREAD_CLASS.getDeclaredField("sCurrentActivityThread");
            currentThreadField.setAccessible(true);
            currentThreadField.set(null, ACTIVITY_THREAD);

            Field systemThreadField = ACTIVITY_THREAD_CLASS.getDeclaredField("mSystemThread");
            systemThreadField.setAccessible(true);
            systemThreadField.setBoolean(ACTIVITY_THREAD, true);
        } catch (Exception e) {
            throw new AssertionError("Failed to initialize ActivityThread runtime", e);
        }
    }

    private static final class ShellContext extends ContextWrapper {
        ShellContext(Context base) {
            super(base);
        }

        @Override
        public String getPackageName() {
            return SHELL_PACKAGE;
        }

        @Override
        public String getOpPackageName() {
            return SHELL_PACKAGE;
        }

        @Override
        public AttributionSource getAttributionSource() {
            if (Build.VERSION.SDK_INT >= 31) {
                return new AttributionSource.Builder(Process.SHELL_UID)
                        .setPackageName(SHELL_PACKAGE)
                        .build();
            }
            return super.getAttributionSource();
        }

        @Override
        public int getDeviceId() {
            return 0;
        }

        @Override
        public Context getApplicationContext() {
            return this;
        }

        @Override
        public Context createPackageContext(String packageName, int flags) {
            return this;
        }

        @Override
        public Object getSystemService(String name) {
            Object service = super.getSystemService(name);
            if (service == null) {
                return null;
            }
            if (Context.CLIPBOARD_SERVICE.equals(name)
                    || "semclipboard".equals(name)
                    || Context.ACTIVITY_SERVICE.equals(name)) {
                try {
                    Field field = service.getClass().getDeclaredField("mContext");
                    field.setAccessible(true);
                    field.set(service, this);
                } catch (Throwable ignored) {
                }
            }
            return service;
        }
    }

    private ShellRuntimeBridge() {
    }

    public static synchronized Context shellContext() {
        if (shellContextInstance == null) {
            shellContextInstance = new ShellContext(querySystemContext());
        }
        return shellContextInstance;
    }

    public static void bootstrapRuntime() {
        if (Build.VERSION.SDK_INT >= 31) {
            initConfigurationController();
        }
        if (!"ONYX".equalsIgnoreCase(Build.BRAND)) {
            initBoundAppInfo();
        }
        initInitialApplication();
    }

    private static Context querySystemContext() {
        try {
            Method method = ACTIVITY_THREAD_CLASS.getDeclaredMethod("getSystemContext");
            return (Context) method.invoke(ACTIVITY_THREAD);
        } catch (Throwable ignored) {
            return null;
        }
    }

    private static void initConfigurationController() {
        try {
            Class<?> controllerClass = Class.forName("android.app.ConfigurationController");
            Class<?> threadInternalClass = Class.forName("android.app.ActivityThreadInternal");
            Constructor<?> ctor = controllerClass.getDeclaredConstructor(threadInternalClass);
            ctor.setAccessible(true);
            Object controller = ctor.newInstance(ACTIVITY_THREAD);

            Field field = ACTIVITY_THREAD_CLASS.getDeclaredField("mConfigurationController");
            field.setAccessible(true);
            field.set(ACTIVITY_THREAD, controller);
        } catch (Throwable ignored) {
        }
    }

    private static void initBoundAppInfo() {
        try {
            Class<?> appBindDataClass = Class.forName("android.app.ActivityThread$AppBindData");
            Constructor<?> ctor = appBindDataClass.getDeclaredConstructor();
            ctor.setAccessible(true);
            Object bindData = ctor.newInstance();

            ApplicationInfo info = new ApplicationInfo();
            info.packageName = SHELL_PACKAGE;

            Field appInfoField = appBindDataClass.getDeclaredField("appInfo");
            appInfoField.setAccessible(true);
            appInfoField.set(bindData, info);

            Field boundAppField = ACTIVITY_THREAD_CLASS.getDeclaredField("mBoundApplication");
            boundAppField.setAccessible(true);
            boundAppField.set(ACTIVITY_THREAD, bindData);
        } catch (Throwable ignored) {
        }
    }

    private static void initInitialApplication() {
        try {
            Application app = Instrumentation.newApplication(Application.class, shellContext());
            Field field = ACTIVITY_THREAD_CLASS.getDeclaredField("mInitialApplication");
            field.setAccessible(true);
            field.set(ACTIVITY_THREAD, app);
        } catch (Throwable ignored) {
        }
    }

    @SuppressLint("WrongConstant,MissingPermission")
    public static AudioRecord openDirectAudioRecord(
            int source,
            int sampleRate,
            int channelConfig,
            int channels,
            int channelMask,
            int encoding
    ) throws Exception {
        Constructor<AudioRecord> ctor = AudioRecord.class.getDeclaredConstructor(long.class);
        ctor.setAccessible(true);
        AudioRecord record = ctor.newInstance(0L);

        Field stateField = AudioRecord.class.getDeclaredField("mRecordingState");
        stateField.setAccessible(true);
        stateField.set(record, AudioRecord.RECORDSTATE_STOPPED);

        Looper looper = Looper.myLooper();
        if (looper == null) {
            looper = Looper.getMainLooper();
        }
        Field looperField = AudioRecord.class.getDeclaredField("mInitializationLooper");
        looperField.setAccessible(true);
        looperField.set(record, looper);

        AudioAttributes.Builder attrBuilder = new AudioAttributes.Builder();
        AudioAttributes.Builder.class.getMethod("setInternalCapturePreset", int.class).invoke(attrBuilder, source);
        AudioAttributes attributes = attrBuilder.build();

        Field attrField = AudioRecord.class.getDeclaredField("mAudioAttributes");
        attrField.setAccessible(true);
        attrField.set(record, attributes);

        Method paramCheck = AudioRecord.class.getDeclaredMethod("audioParamCheck", int.class, int.class, int.class);
        paramCheck.setAccessible(true);
        paramCheck.invoke(record, source, sampleRate, encoding);

        Field channelCountField = AudioRecord.class.getDeclaredField("mChannelCount");
        channelCountField.setAccessible(true);
        channelCountField.set(record, channels);

        Field channelMaskField = AudioRecord.class.getDeclaredField("mChannelMask");
        channelMaskField.setAccessible(true);
        channelMaskField.set(record, channelMask);

        int minBuffer = AudioRecord.getMinBufferSize(sampleRate, channelConfig, encoding);
        int bufferBytes = Math.max(minBuffer * 8, 32768);

        Method buffCheck = AudioRecord.class.getDeclaredMethod("audioBuffSizeCheck", int.class);
        buffCheck.setAccessible(true);
        buffCheck.invoke(record, bufferBytes);

        int[] sampleRates = new int[]{sampleRate};
        int[] sessionIds = new int[]{AudioManager.AUDIO_SESSION_ID_GENERATE};

        int initResult;
        if (Build.VERSION.SDK_INT < 31) {
            Method nativeSetup = AudioRecord.class.getDeclaredMethod(
                    "native_setup", Object.class, Object.class, int[].class, int.class,
                    int.class, int.class, int.class, int[].class, String.class, long.class);
            nativeSetup.setAccessible(true);
            initResult = (int) nativeSetup.invoke(
                    record, new WeakReference<>(record), attributes, sampleRates,
                    channelMask, 0, record.getAudioFormat(), bufferBytes, sessionIds,
                    SHELL_PACKAGE, 0L);
        } else {
            AttributionSource attribution = ((ContextWrapper) shellContext()).getAttributionSource();
            Method scopedMethod = AttributionSource.class.getDeclaredMethod("asScopedParcelState");
            scopedMethod.setAccessible(true);

            try (AutoCloseable scoped = (AutoCloseable) scopedMethod.invoke(attribution)) {
                Parcel parcel = (Parcel) scoped.getClass().getDeclaredMethod("getParcel").invoke(scoped);
                if (Build.VERSION.SDK_INT < 34) {
                    Method nativeSetup = AudioRecord.class.getDeclaredMethod(
                            "native_setup", Object.class, Object.class, int[].class,
                            int.class, int.class, int.class, int.class, int[].class,
                            Parcel.class, long.class, int.class);
                    nativeSetup.setAccessible(true);
                    initResult = (int) nativeSetup.invoke(
                            record, new WeakReference<>(record), attributes, sampleRates,
                            channelMask, 0, record.getAudioFormat(), bufferBytes, sessionIds,
                            parcel, 0L, 0);
                } else {
                    Method nativeSetup = AudioRecord.class.getDeclaredMethod(
                            "native_setup", Object.class, Object.class, int[].class,
                            int.class, int.class, int.class, int.class, int[].class,
                            Parcel.class, long.class, int.class, int.class);
                    nativeSetup.setAccessible(true);
                    initResult = (int) nativeSetup.invoke(
                            record, new WeakReference<>(record), attributes, sampleRates,
                            channelMask, 0, record.getAudioFormat(), bufferBytes, sessionIds,
                            parcel, 0L, 0, 0);
                }
            }
        }

        if (initResult != AudioRecord.SUCCESS) {
            throw new IllegalStateException("AudioRecord native_setup failed with code " + initResult);
        }

        Field rateField = AudioRecord.class.getDeclaredField("mSampleRate");
        rateField.setAccessible(true);
        rateField.set(record, sampleRates[0]);

        Field sessionField = AudioRecord.class.getDeclaredField("mSessionId");
        sessionField.setAccessible(true);
        sessionField.set(record, sessionIds[0]);

        Field initStateField = AudioRecord.class.getDeclaredField("mState");
        initStateField.setAccessible(true);
        initStateField.set(record, AudioRecord.STATE_INITIALIZED);

        return record;
    }
}
