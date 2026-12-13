package com.pulsemirror.agent;

import java.io.BufferedOutputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.io.OutputStream;
import java.nio.charset.StandardCharsets;

public final class FrameChannelWriter {

    public static final byte TYPE_META = 0x01;
    public static final byte TYPE_VIDEO_CONFIG = 0x02;
    public static final byte TYPE_VIDEO_KEYFRAME = 0x03;
    public static final byte TYPE_VIDEO_DELTA = 0x04;
    public static final byte TYPE_AUDIO_PCM = 0x05;
    public static final byte TYPE_LOG_WARN = 0x06;

    private final DataOutputStream out;

    public FrameChannelWriter(OutputStream rawOut) {
        this.out = new DataOutputStream(new BufferedOutputStream(rawOut, 65536));
    }

    public synchronized void writePacket(byte type, byte[] data, int offset, int length) throws IOException {
        out.writeByte(type);
        out.writeInt(length);
        if (length > 0) {
            out.write(data, offset, length);
        }
        out.flush();
    }

    public synchronized void writeMeta(int width, int height, boolean audioActive, String model) throws IOException {
        byte[] modelBytes = (model != null ? model : "Android").getBytes(StandardCharsets.UTF_8);
        int payloadLen = 2 + 2 + 1 + 2 + modelBytes.length;
        out.writeByte(TYPE_META);
        out.writeInt(payloadLen);
        out.writeShort(width);
        out.writeShort(height);
        out.writeByte(audioActive ? 1 : 0);
        out.writeShort(modelBytes.length);
        out.write(modelBytes);
        out.flush();
    }

    public synchronized void writeWarn(String message) {
        if (message == null || message.isEmpty()) {
            return;
        }
        try {
            byte[] bytes = message.getBytes(StandardCharsets.UTF_8);
            out.writeByte(TYPE_LOG_WARN);
            out.writeInt(bytes.length);
            out.write(bytes);
            out.flush();
        } catch (IOException ignored) {
        }
    }
}
