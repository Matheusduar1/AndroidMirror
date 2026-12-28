package com.pulsemirror.agent;

import android.net.LocalServerSocket;
import android.net.LocalSocket;
import android.os.Build;
import android.os.Looper;

import java.io.IOException;

public final class PulseAgent {

    private static final String SOCKET_NAME = "pulsemirror_stream";

    private PulseAgent() {
    }

    public static void main(String... args) {
        int maxSize = args.length > 0 ? parseInt(args[0], 1280) : 1280;
        int bitrate = args.length > 1 ? parseInt(args[1], 8_000_000) : 8_000_000;
        int maxFps = args.length > 2 ? parseInt(args[2], 60) : 60;
        String audioMode = args.length > 3 ? args[3] : "output";

        if (Looper.myLooper() == null) {
            Looper.prepareMainLooper();
        }
        ShellRuntimeBridge.bootstrapRuntime();

        PcmAudioCapturer audioCapturer = new PcmAudioCapturer();
        H264ScreenEncoder videoEncoder = null;

        try (LocalServerSocket serverSocket = new LocalServerSocket(SOCKET_NAME)) {
            System.out.println("PULSEMIRROR_AGENT_READY");
            System.out.flush();

            try (LocalSocket client = serverSocket.accept()) {
                serverSocket.close();

                FrameChannelWriter writer = new FrameChannelWriter(client.getOutputStream());
                String model = (Build.MANUFACTURER + " " + Build.MODEL).trim();

                videoEncoder = new H264ScreenEncoder(maxSize, bitrate, maxFps, writer, model);
                boolean audioOk = audioCapturer.start(audioMode, writer);
                videoEncoder.setAudioActive(audioOk);

                final H264ScreenEncoder encoderRef = videoEncoder;
                Thread videoThread = new Thread(() -> {
                    try {
                        encoderRef.runLoop();
                    } catch (Throwable t) {
                        writer.writeWarn("Erro na captura de vídeo: " + t.getMessage());
                    } finally {
                        try {
                            client.close();
                        } catch (IOException ignored) {
                        }
                    }
                }, "pulsemirror-video");
                videoThread.start();

                DeviceInputInjector input = new DeviceInputInjector(videoEncoder, writer);
                input.runLoop(client.getInputStream());
            }
        } catch (Throwable t) {
            t.printStackTrace(System.err);
        } finally {
            audioCapturer.stop();
            if (videoEncoder != null) {
                videoEncoder.stop();
            }
            System.exit(0);
        }
    }

    private static int parseInt(String value, int fallback) {
        try {
            return Integer.parseInt(value);
        } catch (NumberFormatException e) {
            return fallback;
        }
    }
}
