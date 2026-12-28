package com.pulsemirror.agent;

import android.media.MediaCodec;
import android.media.MediaCodecInfo;
import android.media.MediaFormat;
import android.os.Build;
import android.os.Bundle;
import android.view.Surface;

import java.io.IOException;
import java.nio.ByteBuffer;

public final class H264ScreenEncoder {

    /** Tamanhos (lado maior) tentados quando o encoder do aparelho recusa a resolucao pedida. */
    private static final int[] FALLBACK_SIZES = {1920, 1280, 1024, 800};
    private static final int MAX_CODEC_ERRORS = 10;

    private volatile int maxSize;
    private final int bitrate;
    private final int maxFps;
    private final FrameChannelWriter writer;
    private final String deviceModel;

    private volatile boolean running;
    private volatile boolean audioActive;
    private volatile int currentPhysW = 1080;
    private volatile int currentPhysH = 1920;

    private volatile MediaCodec activeCodec;
    private volatile DisplayBridge.MirrorSurfaceHandle activeDisplay;
    private volatile Surface activeSurface;
    private byte[] cachedSpsPps;

    public H264ScreenEncoder(int maxSize, int bitrate, int maxFps, FrameChannelWriter writer, String deviceModel) {
        this.maxSize = maxSize;
        this.bitrate = bitrate;
        this.maxFps = maxFps;
        this.writer = writer;
        this.deviceModel = deviceModel;
    }

    public void setAudioActive(boolean audioActive) {
        this.audioActive = audioActive;
    }

    public int getPhysWidth() {
        return currentPhysW;
    }

    public int getPhysHeight() {
        return currentPhysH;
    }

    public void requestSyncFrame() {
        MediaCodec codec = activeCodec;
        if (codec != null) {
            try {
                Bundle params = new Bundle();
                params.putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0);
                codec.setParameters(params);
            } catch (Throwable ignored) {
            }
        }
    }

    public void stop() {
        running = false;
        releasePipeline();
    }

    public void runLoop() throws Exception {
        running = true;
        DisplayBridge.DisplayMetricsInfo info = DisplayBridge.queryDisplay(0);
        currentPhysW = info.width;
        currentPhysH = info.height;

        startWithFallback(info);
        boolean gotFrame = false;
        int codecErrors = 0;

        MediaCodec.BufferInfo bufferInfo = new MediaCodec.BufferInfo();
        long lastCheckMs = System.currentTimeMillis();
        int lastRotation = info.rotation;
        int lastW = info.width;
        int lastH = info.height;

        try {
            while (running) {
                long now = System.currentTimeMillis();
                if (now - lastCheckMs >= 300) {
                    lastCheckMs = now;
                    DisplayBridge.DisplayMetricsInfo cur = DisplayBridge.queryDisplay(0);
                    if (cur.width != lastW || cur.height != lastH || cur.rotation != lastRotation) {
                        lastW = cur.width;
                        lastH = cur.height;
                        lastRotation = cur.rotation;
                        currentPhysW = cur.width;
                        currentPhysH = cur.height;

                        releasePipeline();
                        startWithFallback(cur);
                        gotFrame = false;
                        codecErrors = 0;
                    }
                }

                MediaCodec codec = activeCodec;
                if (codec == null) {
                    Thread.sleep(20);
                    continue;
                }

                int index;
                try {
                    index = codec.dequeueOutputBuffer(bufferInfo, 10_000);
                } catch (IllegalStateException e) {
                    Thread.sleep(20);
                    if (running && ++codecErrors >= MAX_CODEC_ERRORS) {
                        // Encoder morreu: sem nenhum quadro ate aqui, a causa provavel e a resolucao.
                        releasePipeline();
                        if (!gotFrame && !reduceMaxSize(Math.max(currentPhysW, currentPhysH))) {
                            throw e;
                        }
                        startWithFallback(DisplayBridge.queryDisplay(0));
                        gotFrame = false;
                        codecErrors = 0;
                    }
                    continue;
                }

                if (index >= 0) {
                    try {
                        ByteBuffer buf = codec.getOutputBuffer(index);
                        if (buf != null && bufferInfo.size > 0) {
                            buf.position(bufferInfo.offset);
                            buf.limit(bufferInfo.offset + bufferInfo.size);
                            byte[] data = new byte[bufferInfo.size];
                            buf.get(data);
                            codecErrors = 0;

                            if ((bufferInfo.flags & MediaCodec.BUFFER_FLAG_CODEC_CONFIG) != 0) {
                                cachedSpsPps = data;
                                writer.writePacket(FrameChannelWriter.TYPE_VIDEO_CONFIG, data, 0, data.length);
                                continue;
                            }
                            gotFrame = true;
                            if ((bufferInfo.flags & MediaCodec.BUFFER_FLAG_KEY_FRAME) != 0) {
                                byte[] payload = ensureSpsPpsPrefix(data, cachedSpsPps);
                                writer.writePacket(FrameChannelWriter.TYPE_VIDEO_KEYFRAME, payload, 0, payload.length);
                            } else {
                                writer.writePacket(FrameChannelWriter.TYPE_VIDEO_DELTA, data, 0, data.length);
                            }
                        }
                    } finally {
                        codec.releaseOutputBuffer(index, false);
                    }
                }
            }
        } finally {
            releasePipeline();
        }
    }

    /** Inicia a captura; se o encoder recusar o tamanho, tenta resolucoes menores. */
    private void startWithFallback(DisplayBridge.DisplayMetricsInfo info) throws Exception {
        while (true) {
            int[] dims = computeVideoSize(info.width, info.height, maxSize);
            try {
                startPipeline(info, dims[0], dims[1]);
                writer.writeMeta(dims[0], dims[1], audioActive, deviceModel);
                return;
            } catch (IOException e) {
                throw e;
            } catch (Exception e) {
                if (!running || !reduceMaxSize(Math.max(info.width, info.height))) {
                    throw e;
                }
                writer.writeWarn("O celular não suporta gravar " + dims[0] + "x" + dims[1]
                        + "; usando uma resolução menor.");
            }
        }
    }

    private boolean reduceMaxSize(int physMajor) {
        int current = maxSize > 0 ? Math.min(maxSize, physMajor) : physMajor;
        for (int size : FALLBACK_SIZES) {
            if (size < current) {
                maxSize = size;
                return true;
            }
        }
        return false;
    }

    private void startPipeline(DisplayBridge.DisplayMetricsInfo info, int width, int height) throws Exception {
        cachedSpsPps = null;
        MediaCodec codec = createAndConfigureCodec(width, height);
        // Publicado antes de continuar para que releasePipeline() limpe tudo se algo falhar no meio.
        activeCodec = codec;
        try {
            Surface surface = codec.createInputSurface();
            activeSurface = surface;
            activeDisplay = DisplayBridge.attachMirrorSurface("pulsemirror", width, height, 0, surface, info);
            codec.start();
        } catch (Exception e) {
            releasePipeline();
            throw e;
        }
    }

    private void releasePipeline() {
        DisplayBridge.MirrorSurfaceHandle display = activeDisplay;
        activeDisplay = null;
        if (display != null) {
            display.release();
        }

        MediaCodec codec = activeCodec;
        activeCodec = null;
        if (codec != null) {
            try {
                codec.stop();
            } catch (Throwable ignored) {
            }
            try {
                codec.release();
            } catch (Throwable ignored) {
            }
        }

        Surface surface = activeSurface;
        activeSurface = null;
        if (surface != null) {
            try {
                surface.release();
            } catch (Throwable ignored) {
            }
        }
    }

    private MediaCodec createAndConfigureCodec(int width, int height) throws IOException {
        MediaCodec codec = MediaCodec.createEncoderByType("video/avc");
        try {
            codec.configure(buildFormat(width, height, true), null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            return codec;
        } catch (Throwable ignored) {
            try {
                codec.release();
            } catch (Throwable ignored2) {
            }
            MediaCodec fallback = MediaCodec.createEncoderByType("video/avc");
            fallback.configure(buildFormat(width, height, false), null, null, MediaCodec.CONFIGURE_FLAG_ENCODE);
            return fallback;
        }
    }

    private MediaFormat buildFormat(int width, int height, boolean lowLatencyHints) {
        MediaFormat format = MediaFormat.createVideoFormat("video/avc", width, height);
        format.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface);
        format.setInteger(MediaFormat.KEY_BIT_RATE, bitrate);
        format.setInteger(MediaFormat.KEY_FRAME_RATE, maxFps);
        format.setInteger(MediaFormat.KEY_I_FRAME_INTERVAL, 2);
        format.setLong(MediaFormat.KEY_REPEAT_PREVIOUS_FRAME_AFTER, 100_000L);
        if (lowLatencyHints) {
            // KEY_FRAME_RATE e so uma dica: sem isto, telas de 90/120 Hz enviam quadros demais.
            format.setFloat("max-fps-to-encoder", maxFps);
            if (Build.VERSION.SDK_INT >= 29) {
                format.setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0);
            }
            if (Build.VERSION.SDK_INT >= 30) {
                format.setInteger(MediaFormat.KEY_LOW_LATENCY, 1);
            }
        }
        return format;
    }

    private static int[] computeVideoSize(int physW, int physH, int maxSize) {
        if (maxSize <= 0 || Math.max(physW, physH) <= maxSize) {
            return new int[]{roundDown8(physW), roundDown8(physH)};
        }
        boolean portrait = physH >= physW;
        int major = maxSize;
        int minor = portrait
                ? (int) Math.round((double) physW * maxSize / physH)
                : (int) Math.round((double) physH * maxSize / physW);
        int w = portrait ? minor : major;
        int h = portrait ? major : minor;
        return new int[]{roundDown8(w), roundDown8(h)};
    }

    private static int roundDown8(int v) {
        return Math.max(128, v & ~7);
    }

    private static byte[] ensureSpsPpsPrefix(byte[] frame, byte[] spsPps) {
        if (spsPps == null || spsPps.length == 0 || startsWithSps(frame)) {
            return frame;
        }
        byte[] combined = new byte[spsPps.length + frame.length];
        System.arraycopy(spsPps, 0, combined, 0, spsPps.length);
        System.arraycopy(frame, 0, combined, spsPps.length, frame.length);
        return combined;
    }

    private static boolean startsWithSps(byte[] data) {
        if (data.length >= 5 && data[0] == 0 && data[1] == 0 && data[2] == 0 && data[3] == 1) {
            return (data[4] & 0x1F) == 7;
        }
        if (data.length >= 4 && data[0] == 0 && data[1] == 0 && data[2] == 1) {
            return (data[3] & 0x1F) == 7;
        }
        return false;
    }
}
