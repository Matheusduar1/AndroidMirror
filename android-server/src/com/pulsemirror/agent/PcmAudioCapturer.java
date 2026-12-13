package com.pulsemirror.agent;

import android.annotation.SuppressLint;
import android.content.Context;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioRecord;
import android.media.MediaRecorder;
import android.os.Build;
import android.os.Process;
import android.os.SystemClock;

import java.lang.reflect.Method;
import java.util.ArrayList;
import java.util.List;

@SuppressLint("PrivateApi,DiscouragedPrivateApi")
public final class PcmAudioCapturer {

    public static final int SAMPLE_RATE = 48000;
    public static final int CHANNEL_CONFIG = AudioFormat.CHANNEL_IN_STEREO;
    public static final int CHANNELS = 2;
    public static final int CHANNEL_MASK = AudioFormat.CHANNEL_IN_LEFT | AudioFormat.CHANNEL_IN_RIGHT;
    public static final int ENCODING = AudioFormat.ENCODING_PCM_16BIT;
    public static final int CHUNK_BYTES = 4096;

    private volatile boolean running;
    private AudioRecord recorder;
    private Thread thread;
    private Class<?> audioPolicyClass;
    private Object audioPolicy;

    public boolean start(String mode, FrameChannelWriter writer) {
        if (mode == null || "none".equalsIgnoreCase(mode)) {
            return false;
        }

        try {
            if ("mic".equalsIgnoreCase(mode)) {
                recorder = initAndStartRecorder(MediaRecorder.AudioSource.MIC);
            } else if ("dup".equalsIgnoreCase(mode)) {
                recorder = initPlaybackOrFallback(true, writer);
            } else {
                if (Build.VERSION.SDK_INT < 30) {
                    writer.writeWarn("Audio interno requer Android 11+. Use o modo Microfone ou apenas video.");
                    return false;
                }
                recorder = initOutputWithFallbacks();
            }
        } catch (Throwable t) {
            writer.writeWarn("Nao foi possivel capturar audio neste aparelho: " + t.getMessage());
            stop();
            return false;
        }

        running = true;
        thread = new Thread(() -> captureLoop(writer), "pulsemirror-audio");
        thread.start();
        return true;
    }

    public void stop() {
        running = false;
        AudioRecord r = recorder;
        recorder = null;
        if (r != null) {
            try {
                r.release();
            } catch (Throwable ignored) {
            }
        }
        unregisterAudioPolicy();
        Thread t = thread;
        thread = null;
        if (t != null && t != Thread.currentThread()) {
            try {
                t.join(500);
            } catch (InterruptedException ignored) {
                Thread.currentThread().interrupt();
            }
        }
    }

    private AudioRecord initPlaybackOrFallback(boolean keepPlayingOnDevice, FrameChannelWriter writer) throws Exception {
        if (Build.VERSION.SDK_INT >= 33) {
            try {
                AudioRecord policyRecord = createAudioPolicyRecord(keepPlayingOnDevice);
                policyRecord.startRecording();
                return policyRecord;
            } catch (Throwable t) {
                writer.writeWarn("Audio PC+Celular indisponivel nesta ROM (" + t.getMessage() + "), tentando audio interno padrao.");
                unregisterAudioPolicy();
            }
        } else {
            writer.writeWarn("Audio simultaneo PC+Celular requer Android 13+; usando modo padrao.");
        }
        if (Build.VERSION.SDK_INT < 30) {
            throw new IllegalStateException("Audio interno requer Android 11+");
        }
        return initOutputWithFallbacks();
    }

    private AudioRecord initOutputWithFallbacks() throws Exception {
        try {
            return initAndStartRecorder(MediaRecorder.AudioSource.REMOTE_SUBMIX);
        } catch (Throwable firstError) {
            if (Build.VERSION.SDK_INT >= 33) {
                try {
                    AudioRecord policyRecord = createAudioPolicyRecord(false);
                    policyRecord.startRecording();
                    return policyRecord;
                } catch (Throwable policyError) {
                    unregisterAudioPolicy();
                    firstError.addSuppressed(policyError);
                }
            }
            if (firstError instanceof Exception) {
                throw (Exception) firstError;
            }
            throw new RuntimeException(firstError);
        }
    }

    private AudioRecord initAndStartRecorder(int source) throws Exception {
        if (Build.VERSION.SDK_INT == 30 && source == MediaRecorder.AudioSource.REMOTE_SUBMIX) {
            return startWithAndroid11ForegroundBridge(source);
        }
        AudioRecord record = createAudioRecord(source);
        record.startRecording();
        return record;
    }

    private AudioRecord startWithAndroid11ForegroundBridge(int source) throws Exception {
        runShellQuiet("am", "start", "-n", "com.android.shell/.HeapDumpActivity");
        try {
            Exception lastError = null;
            for (int attempt = 0; attempt < 5; attempt++) {
                SystemClock.sleep(100);
                AudioRecord attemptRec = null;
                try {
                    attemptRec = createAudioRecord(source);
                    attemptRec.startRecording();
                    return attemptRec;
                } catch (UnsupportedOperationException e) {
                    lastError = e;
                    if (attemptRec != null) {
                        try {
                            attemptRec.release();
                        } catch (Throwable ignored) {
                        }
                    }
                }
            }
            throw new IllegalStateException("Android 11 exige a tela desbloqueada ao iniciar audio interno.", lastError);
        } finally {
            runShellQuiet("am", "force-stop", ShellRuntimeBridge.SHELL_PACKAGE);
        }
    }

    @SuppressLint({"WrongConstant", "MissingPermission"})
    private static AudioRecord createAudioRecord(int source) throws Exception {
        int minBuf = AudioRecord.getMinBufferSize(SAMPLE_RATE, CHANNEL_CONFIG, ENCODING);
        int bufferSize = Math.max(minBuf * 8, 32768);

        try {
            AudioFormat format = new AudioFormat.Builder()
                    .setEncoding(ENCODING)
                    .setSampleRate(SAMPLE_RATE)
                    .setChannelMask(CHANNEL_CONFIG)
                    .build();

            AudioRecord.Builder builder = new AudioRecord.Builder()
                    .setAudioSource(source)
                    .setAudioFormat(format)
                    .setBufferSizeInBytes(bufferSize);

            if (Build.VERSION.SDK_INT >= 31) {
                builder.setContext(ShellRuntimeBridge.shellContext());
            }

            AudioRecord record = builder.build();
            if (record.getState() != AudioRecord.STATE_INITIALIZED) {
                record.release();
                throw new IllegalStateException("AudioRecord nao inicializado");
            }
            return record;
        } catch (Throwable e) {
            return ShellRuntimeBridge.openDirectAudioRecord(
                    source, SAMPLE_RATE, CHANNEL_CONFIG, CHANNELS, CHANNEL_MASK, ENCODING);
        }
    }

    private AudioRecord createAudioPolicyRecord(boolean keepPlayingOnDevice) throws Exception {
        Class<?> audioMixingRuleClass = Class.forName("android.media.audiopolicy.AudioMixingRule");
        Class<?> audioMixingRuleBuilderClass = Class.forName("android.media.audiopolicy.AudioMixingRule$Builder");
        Object ruleBuilder = audioMixingRuleBuilderClass.getConstructor().newInstance();

        int mixRolePlayers = audioMixingRuleClass.getField("MIX_ROLE_PLAYERS").getInt(null);
        audioMixingRuleBuilderClass.getMethod("setTargetMixRole", int.class).invoke(ruleBuilder, mixRolePlayers);

        List<Integer> usages = new ArrayList<>();
        usages.add(AudioAttributes.USAGE_ALARM);
        usages.add(AudioAttributes.USAGE_ASSISTANCE_ACCESSIBILITY);
        usages.add(AudioAttributes.USAGE_ASSISTANCE_NAVIGATION_GUIDANCE);
        usages.add(AudioAttributes.USAGE_ASSISTANCE_SONIFICATION);
        usages.add(AudioAttributes.USAGE_ASSISTANT);
        usages.add(AudioAttributes.USAGE_GAME);
        usages.add(AudioAttributes.USAGE_MEDIA);
        usages.add(AudioAttributes.USAGE_NOTIFICATION);
        usages.add(AudioAttributes.USAGE_NOTIFICATION_EVENT);
        usages.add(AudioAttributes.USAGE_NOTIFICATION_RINGTONE);
        usages.add(AudioAttributes.USAGE_UNKNOWN);
        usages.add(AudioAttributes.USAGE_VOICE_COMMUNICATION_SIGNALLING);

        if (Build.VERSION.SDK_INT >= 34) {
            usages.add(AudioAttributes.USAGE_VOICE_COMMUNICATION);
            try {
                audioMixingRuleBuilderClass.getMethod("voiceCommunicationCaptureAllowed", boolean.class)
                        .invoke(ruleBuilder, true);
            } catch (NoSuchMethodException ignored) {
            }
        }

        int ruleMatchUsage = audioMixingRuleClass.getField("RULE_MATCH_ATTRIBUTE_USAGE").getInt(null);
        Method addMixRule = audioMixingRuleBuilderClass.getMethod("addMixRule", int.class, Object.class);
        for (int usage : usages) {
            AudioAttributes attr = new AudioAttributes.Builder().setUsage(usage).build();
            addMixRule.invoke(ruleBuilder, ruleMatchUsage, attr);
        }

        Object rule = audioMixingRuleBuilderClass.getMethod("build").invoke(ruleBuilder);

        Class<?> audioMixClass = Class.forName("android.media.audiopolicy.AudioMix");
        Class<?> audioMixBuilderClass = Class.forName("android.media.audiopolicy.AudioMix$Builder");
        Object mixBuilder = audioMixBuilderClass.getConstructor(audioMixingRuleClass).newInstance(rule);

        AudioFormat format = new AudioFormat.Builder()
                .setEncoding(ENCODING)
                .setSampleRate(SAMPLE_RATE)
                .setChannelMask(CHANNEL_CONFIG)
                .build();
        audioMixBuilderClass.getMethod("setFormat", AudioFormat.class).invoke(mixBuilder, format);

        String routeFlagName = keepPlayingOnDevice ? "ROUTE_FLAG_LOOP_BACK_RENDER" : "ROUTE_FLAG_LOOP_BACK";
        int routeFlags = audioMixClass.getField(routeFlagName).getInt(null);
        audioMixBuilderClass.getMethod("setRouteFlags", int.class).invoke(mixBuilder, routeFlags);

        Object mix = audioMixBuilderClass.getMethod("build").invoke(mixBuilder);

        Class<?> policyClass = Class.forName("android.media.audiopolicy.AudioPolicy");
        Class<?> policyBuilderClass = Class.forName("android.media.audiopolicy.AudioPolicy$Builder");
        Object policyBuilder = policyBuilderClass.getConstructor(Context.class).newInstance(ShellRuntimeBridge.shellContext());
        policyBuilderClass.getMethod("addMix", audioMixClass).invoke(policyBuilder, mix);
        Object policy = policyBuilderClass.getMethod("build").invoke(policyBuilder);

        Method registerStatic = AudioManager.class.getDeclaredMethod("registerAudioPolicyStatic", policyClass);
        registerStatic.setAccessible(true);
        int result = (int) registerStatic.invoke(null, policy);
        if (result != 0) {
            throw new IllegalStateException("registerAudioPolicyStatic retornou " + result);
        }

        this.audioPolicyClass = policyClass;
        this.audioPolicy = policy;

        AudioRecord record = (AudioRecord) policyClass.getMethod("createAudioRecordSink", audioMixClass).invoke(policy, mix);
        if (record == null || record.getState() != AudioRecord.STATE_INITIALIZED) {
            throw new IllegalStateException("createAudioRecordSink falhou");
        }
        return record;
    }

    private void unregisterAudioPolicy() {
        Object policy = this.audioPolicy;
        Class<?> policyClass = this.audioPolicyClass;
        this.audioPolicy = null;
        this.audioPolicyClass = null;
        if (policy != null && policyClass != null) {
            try {
                Method method = AudioManager.class.getDeclaredMethod("unregisterAudioPolicyAsyncStatic", policyClass);
                method.setAccessible(true);
                method.invoke(null, policy);
            } catch (Throwable ignored) {
            }
        }
    }

    private void captureLoop(FrameChannelWriter writer) {
        Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO);
        byte[] buffer = new byte[CHUNK_BYTES];
        while (running) {
            AudioRecord r = recorder;
            if (r == null) {
                break;
            }
            int read = r.read(buffer, 0, buffer.length);
            if (read > 0) {
                try {
                    writer.writePacket(FrameChannelWriter.TYPE_AUDIO_PCM, buffer, 0, read);
                } catch (Throwable ignored) {
                    break;
                }
            } else if (read < 0) {
                break;
            }
        }
    }

    private static void runShellQuiet(String... cmd) {
        try {
            ProcessBuilder pb = new ProcessBuilder(cmd);
            pb.redirectErrorStream(true);
            java.lang.Process p = pb.start();
            p.waitFor();
        } catch (Throwable ignored) {
        }
    }
}
