package org.selfhosted.jarvis.tap;

import android.annotation.SuppressLint;
import android.app.Application;
import android.content.AttributionSource;
import android.content.Context;
import android.content.ContextWrapper;
import android.content.pm.ApplicationInfo;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioRecord;
import android.media.AudioTrack;
import android.os.Build;
import android.os.Looper;
import android.os.Process;

import java.io.BufferedReader;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.io.PrintStream;
import java.lang.reflect.Constructor;
import java.lang.reflect.Field;
import java.lang.reflect.Method;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.nio.charset.StandardCharsets;

/**
 * Jarvis' own shell helper (replaces Shizuku). Jarvis starts it once over its built-in wireless-debugging link:
 *   CLASSPATH=/data/local/tmp/jarvis-tap.dex setsid app_process / org.selfhosted.jarvis.tap.TapServer <port> <token> &
 * (its own tiny dex, built by the buildTapDex Gradle task, shipped in the app's assets)
 * It runs as the shell user until the phone restarts, listens on 127.0.0.1:<port> only, and answers only
 * requests that start with the secret token (other apps can't read a shell process' arguments).
 *
 * Requests (one line):  "<token> PING" | "<token> TAP <audioSource>" | "<token> PLAY [excludeUid]" | "<token> GRANT" | "<token> QUIT"
 *                       | "<token> SET <setting> <value>"  (phone settings by voice; fixed list, see setting())
 * TAP streams 16 kHz mono 16-bit PCM of the call audio until Jarvis closes the socket.
 * PLAY (v5, Android 13+) streams 16 kHz mono 16-bit PCM of what the phone itself plays (media / games / unknown
 * usages; apps that forbid capture are silent) while it keeps playing on the speaker. First a line "OK" or "ERR ...",
 * then raw PCM. Used by listening memory. The capture is scrcpy's "playback" audio source (--audio-dup).
 * VOIP [render|loop|auto] (v6) streams the far side of meeting / VoIP apps (Teams, Zoom, Meet, WhatsApp, browser
 * WebRTC = USAGE_VOICE_COMMUNICATION players), first line "OK <method>" or "ERR ...". render = playback capture that
 * keeps playing (needs CAPTURE_VOICE_COMMUNICATION_OUTPUT); loop = the meeting sound is routed into the capture and the
 * helper plays it straight back with the same usage, so the owner still hears it (shell's MODIFY_AUDIO_ROUTING).
 * WHO (v6): one JSON line with the audio mode and the active players (uid, packages, usage, state).
 * PROBE [seconds] (v6): tries every capture method on what plays now, one JSON line with levels (diagnostics).
 * INSTALL <apk path> (v6): updates Jarvis itself (pm install -r; the file must be a org.selfhosted.jarvis APK, and
 * Android only accepts it when it is signed with the same key as the installed app).
 * SHOT [png] (v7): one screenshot of the display (shell `screencap`; raw RGBA by default, PNG with "png"):
 * first a line "OK <bytes>", then the bytes. Used by the meeting assistant's Read screen / crop.
 * REC <seconds> (v7): a short `screenrecord` (1-5 s, small size) of the display, "OK <bytes>" + the MP4: lets
 * Jarvis check that its boxes stay out of screen recordings / screen sharing (both use a virtual display).
 * Workarounds so AudioRecord accepts a shell-uid caller are adapted from scrcpy (Apache-2.0, Genymobile).
 */
public final class TapServer {
    public static final int VERSION = 7;
    private static final String SHELL = "com.android.shell";
    private static final String APP = "org.selfhosted.jarvis";
    private static Class<?> atClass;
    private static Object at;
    private static String token;

    public static void main(String[] args) {
        try { System.setErr(new PrintStream(new FileOutputStream("/data/local/tmp/jarvis-tap.log", true), true)); } catch (Exception ignored) {}
        int port = Integer.parseInt(args[0]);
        token = args[1];
        ServerSocket ss;
        try {
            ss = new ServerSocket(port, 4, InetAddress.getByName("127.0.0.1"));
        } catch (IOException e) {
            log("port busy, another helper is running: " + e.getMessage());
            System.exit(0);
            return;
        }
        try {
            Looper.prepareMainLooper();
            workarounds();
        } catch (Throwable t) { log("workarounds: " + t); }
        log("helper v" + VERSION + " pid " + Process.myPid() + " on " + port);
        while (true) {
            try {
                final Socket s = ss.accept();
                new Thread(() -> handle(s)).start();
            } catch (IOException e) { log("accept: " + e); }
        }
    }

    private static void log(String s) { System.err.println(new java.util.Date() + " " + s); }

    private static void handle(Socket s) {
        try (Socket sock = s) {
            sock.setSoTimeout(5000);
            InputStream in = sock.getInputStream();
            OutputStream out = sock.getOutputStream();
            String line = new BufferedReader(new InputStreamReader(in, StandardCharsets.UTF_8), 1).readLine();
            if (line == null || !line.startsWith(token + " ")) return;
            String cmd = line.substring(token.length() + 1).trim();
            sock.setSoTimeout(0);
            if (cmd.equals("PING")) {
                out.write(("PONG " + VERSION + " " + Process.myPid() + "\n").getBytes());
            } else if (cmd.startsWith("TAP ")) {
                record(Integer.parseInt(cmd.substring(4).trim()), out);
            } else if (cmd.equals("PLAY") || cmd.startsWith("PLAY ")) {
                int exclude = -1;
                try { exclude = Integer.parseInt(cmd.substring(4).trim()); } catch (NumberFormatException ignored) {}
                playback(exclude, out);
            } else if (cmd.equals("VOIP") || cmd.startsWith("VOIP ")) {
                voip(cmd.length() > 5 ? cmd.substring(5).trim() : "auto", out);
            } else if (cmd.equals("WHO")) {
                out.write((who().toString() + "\n").getBytes(StandardCharsets.UTF_8));
            } else if (cmd.equals("PROBE") || cmd.startsWith("PROBE ")) {
                double sec = 1.5;
                try { sec = Math.max(0.5, Math.min(5, Double.parseDouble(cmd.substring(6).trim()))); } catch (Exception ignored) {}
                out.write((probe(sec).toString() + "\n").getBytes(StandardCharsets.UTF_8));
            } else if (cmd.startsWith("INSTALL ")) {
                out.write((install(cmd.substring(8).trim()) + "\n").getBytes(StandardCharsets.UTF_8));
            } else if (cmd.equals("SHOT") || cmd.startsWith("SHOT ")) {
                byte[] b = run(cmd.endsWith("png") ? new String[]{"/system/bin/screencap", "-p"} : new String[]{"/system/bin/screencap"});
                out.write(("OK " + b.length + "\n").getBytes());
                out.write(b);
            } else if (cmd.startsWith("REC ")) {
                int sec = 2;
                try { sec = Math.max(1, Math.min(5, Integer.parseInt(cmd.substring(4).trim()))); } catch (NumberFormatException ignored) {}
                String f = "/data/local/tmp/jarvis-rec.mp4";
                new java.io.File(f).delete();
                java.lang.Process p = new ProcessBuilder("/system/bin/screenrecord", "--time-limit", String.valueOf(sec), "--size", "540x1200",
                        "--bit-rate", "1500000", f).redirectErrorStream(true).start();
                String o = new String(readAll(p.getInputStream()), StandardCharsets.UTF_8).trim();
                int code = p.waitFor();
                java.io.File mf = new java.io.File(f);
                if (code != 0 || !mf.isFile()) {
                    // some displays refuse 540x1200: let screenrecord pick the size
                    p = new ProcessBuilder("/system/bin/screenrecord", "--time-limit", String.valueOf(sec), "--bit-rate", "1500000", f).redirectErrorStream(true).start();
                    o += " | " + new String(readAll(p.getInputStream()), StandardCharsets.UTF_8).trim();
                    code = p.waitFor();
                }
                if (!mf.isFile()) out.write(("ERR " + code + " " + o.replace('\n', ' ') + "\n").getBytes());
                else {
                    byte[] b = readAll(new java.io.FileInputStream(mf));
                    mf.delete();
                    out.write(("OK " + b.length + "\n").getBytes());
                    out.write(b);
                }
            } else if (cmd.equals("LOG")) {
                byte[] all = readAll(new java.io.FileInputStream("/data/local/tmp/jarvis-tap.log"));
                int from = Math.max(0, all.length - 6000);
                out.write(all, from, all.length - from);
            } else if (cmd.equals("GRANT")) {
                // lets Jarvis switch wireless debugging on/off itself (restart the helper after a reboot)
                java.lang.Process p = new ProcessBuilder("/system/bin/pm", "grant", APP, "android.permission.WRITE_SECURE_SETTINGS")
                        .redirectErrorStream(true).start();
                String o = new String(readAll(p.getInputStream()), StandardCharsets.UTF_8).trim();
                out.write(("exit " + p.waitFor() + " " + o + "\n").getBytes());
            } else if (cmd.startsWith("SET ")) {
                String[] a = cmd.substring(4).trim().split(" ");
                String[] sh = setting(a[0], a.length > 1 ? a[1] : "");
                if (sh == null) { out.write("ERR unknown setting\n".getBytes()); }
                else {
                    StringBuilder o = new StringBuilder(); int code = 0;
                    for (String c : sh) {
                        java.lang.Process p = new ProcessBuilder("/system/bin/sh", "-c", c).redirectErrorStream(true).start();
                        o.append(new String(readAll(p.getInputStream()), StandardCharsets.UTF_8).trim()).append(' ');
                        code |= p.waitFor();
                    }
                    out.write(((code == 0 ? "OK " : "ERR ") + o.toString().trim().replace('\n', ' ') + "\n").getBytes());
                }
            } else if (cmd.equals("QUIT")) {
                out.write("BYE\n".getBytes());
                out.flush();
                log("quit");
                System.exit(0);
            }
            out.flush();
        } catch (Throwable t) { log("request: " + t); }
    }

    /** The only settings Jarvis may change, each mapped to fixed shell commands (values are checked, nothing is passed through). */
    private static String[] setting(String name, String v) {
        boolean on = v.equals("on");
        if (!on && !v.equals("off") && !name.equals("brightness")) return null;
        switch (name) {
            case "wifi": return new String[]{"svc wifi " + (on ? "enable" : "disable")};
            case "bluetooth": return new String[]{"svc bluetooth " + (on ? "enable" : "disable")};
            case "data": return new String[]{"svc data " + (on ? "enable" : "disable")};
            case "airplane": return new String[]{"cmd connectivity airplane-mode " + (on ? "enable" : "disable")};
            case "batterysaver": return new String[]{"cmd power set-mode " + (on ? "1" : "0")};
            case "dnd": return new String[]{"cmd notification set_dnd " + (on ? "priority" : "off")};
            case "location": return new String[]{"cmd location set-location-enabled " + (on ? "true" : "false")};
            case "rotation": return new String[]{"settings put system accelerometer_rotation " + (on ? "1" : "0")};
            case "nfc": return new String[]{"svc nfc " + (on ? "enable" : "disable")};
            case "brightness": {
                int pct;
                try { pct = Math.max(1, Math.min(100, Integer.parseInt(v))); } catch (NumberFormatException e) { return null; }
                return new String[]{"settings put system screen_brightness_mode 0", "settings put system screen_brightness " + Math.round(pct * 2.55)};
            }
            case "autobrightness": return new String[]{"settings put system screen_brightness_mode " + (on ? "1" : "0")};
        }
        return null;
    }

    private static byte[] run(String[] cmd) throws Exception {
        java.lang.Process p = new ProcessBuilder(cmd).start();
        byte[] b = readAll(p.getInputStream());
        p.waitFor();
        return b;
    }

    private static byte[] readAll(InputStream in) throws IOException {
        java.io.ByteArrayOutputStream b = new java.io.ByteArrayOutputStream();
        byte[] buf = new byte[4096];
        int n;
        while ((n = in.read(buf)) > 0) b.write(buf, 0, n);
        return b.toByteArray();
    }

    @SuppressLint("MissingPermission")
    private static void record(int source, OutputStream out) throws Exception {
        final int rate = 48000;
        AudioFormat fmt = new AudioFormat.Builder()
                .setEncoding(AudioFormat.ENCODING_PCM_16BIT).setSampleRate(rate)
                .setChannelMask(AudioFormat.CHANNEL_IN_STEREO).build();
        int min = AudioRecord.getMinBufferSize(rate, AudioFormat.CHANNEL_IN_STEREO, AudioFormat.ENCODING_PCM_16BIT);
        AudioRecord.Builder b = new AudioRecord.Builder();
        if (Build.VERSION.SDK_INT >= 31) b.setContext(fake());
        b.setAudioSource(source).setAudioFormat(fmt).setBufferSizeInBytes(Math.max(8 * min, 48000));
        AudioRecord rec = b.build();
        if (rec.getState() != AudioRecord.STATE_INITIALIZED) throw new IllegalStateException("AudioRecord not initialised (source " + source + ")");
        rec.startRecording();
        log("tap: recording source " + source);
        try { pump(rec, out); }
        finally {
            try { rec.stop(); } catch (Exception ignored) {}
            rec.release();
        }
    }

    /** 48 kHz stereo -> 16 kHz mono, written until the client closes the socket. */
    private static void pump(AudioRecord rec, OutputStream out) {
        short[] in = new short[960 * 2];           // 20 ms of 48 kHz stereo
        byte[] o = new byte[320 * 2];              // 20 ms of 16 kHz mono
        try {
            while (true) {
                int n = rec.read(in, 0, in.length, AudioRecord.READ_BLOCKING);
                if (n < 0) throw new IOException("read error " + n);
                int k = 0;
                for (int i = 0; i + 6 <= n; i += 6) {   // stereo -> mono, 3:1 decimation (box filter)
                    int v = (in[i] + in[i + 1] + in[i + 2] + in[i + 3] + in[i + 4] + in[i + 5]) / 6;
                    o[k++] = (byte) v;
                    o[k++] = (byte) (v >> 8);
                }
                out.write(o, 0, k);
                out.flush();
            }
        } catch (IOException e) {
            log("stream stopped (" + e.getMessage() + ")");
        }
    }

    // ---------------- device playback capture (adapted from scrcpy's AudioPlaybackCapture, Apache-2.0, Genymobile) ----------------
    // AudioMixingRule (players, by usage) -> AudioMix with ROUTE_FLAG_LOOP_BACK_RENDER (also keeps playing on the
    // phone) -> AudioPolicy registered with the audio service (shell has MODIFY_AUDIO_ROUTING) -> AudioRecord sink.
    // All of it is @SystemApi, so everything goes through reflection.

    /**
     * Registers a dynamic playback mix (players with these usages, minus excludeUid) and returns {policy, AudioRecord}
     * (not started). routeFlags: ROUTE_FLAG_LOOP_BACK_RENDER (copy, keeps playing) or ROUTE_FLAG_LOOP_BACK (moves the
     * sound into the capture only). voiceComm: ask for voice-communication capture (needs CAPTURE_VOICE_COMMUNICATION_OUTPUT).
     */
    @SuppressLint({"PrivateApi", "MissingPermission"})
    private static Object[] mixRecord(int[] usages, String routeFlag, int excludeUid, boolean voiceComm) throws Throwable {
        Object policy = null;
        AudioRecord rec = null;
        try {
            Class<?> ruleC = Class.forName("android.media.audiopolicy.AudioMixingRule");
            Class<?> ruleB = Class.forName("android.media.audiopolicy.AudioMixingRule$Builder");
            Object rb = ruleB.getConstructor().newInstance();
            ruleB.getMethod("setTargetMixRole", int.class).invoke(rb, ruleC.getField("MIX_ROLE_PLAYERS").getInt(null));
            int byUsage = ruleC.getField("RULE_MATCH_ATTRIBUTE_USAGE").getInt(null);
            Method addRule = ruleB.getMethod("addMixRule", int.class, Object.class);
            int rules = 0;
            for (int usage : usages) {
                try {
                    addRule.invoke(rb, byUsage, new AudioAttributes.Builder().setUsage(usage).build());
                    rules++;
                } catch (Throwable t) { log("mix: usage " + usage + ": " + cause(t)); }
            }
            if (rules == 0) throw new IllegalStateException("no mix rule accepted");
            if (excludeUid > 0) {
                try { addRule.invoke(rb, ruleC.getField("RULE_EXCLUDE_UID").getInt(null), Integer.valueOf(excludeUid)); }
                catch (Throwable t) { log("mix: exclude uid: " + cause(t)); }
            }
            if (voiceComm) {
                try { ruleB.getMethod("voiceCommunicationCaptureAllowed", boolean.class).invoke(rb, true); }
                catch (Throwable t) { log("mix: voice capture flag: " + cause(t)); }
            }
            Object rule = ruleB.getMethod("build").invoke(rb);

            Class<?> mixC = Class.forName("android.media.audiopolicy.AudioMix");
            Class<?> mixB = Class.forName("android.media.audiopolicy.AudioMix$Builder");
            Object mb = mixB.getConstructor(ruleC).newInstance(rule);
            AudioFormat fmt = new AudioFormat.Builder().setEncoding(AudioFormat.ENCODING_PCM_16BIT).setSampleRate(48000)
                    .setChannelMask(AudioFormat.CHANNEL_IN_STEREO).build();
            mixB.getMethod("setFormat", AudioFormat.class).invoke(mb, fmt);
            mixB.getMethod("setRouteFlags", int.class).invoke(mb, mixC.getField(routeFlag).getInt(null));
            Object mix = mixB.getMethod("build").invoke(mb);

            Class<?> polC = Class.forName("android.media.audiopolicy.AudioPolicy");
            Class<?> polB = Class.forName("android.media.audiopolicy.AudioPolicy$Builder");
            Object pb = polB.getConstructor(Context.class).newInstance(fake());
            polB.getMethod("addMix", mixC).invoke(pb, mix);
            policy = polB.getMethod("build").invoke(pb);

            int res;
            try {
                Method reg = AudioManager.class.getDeclaredMethod("registerAudioPolicyStatic", polC);
                reg.setAccessible(true);
                res = (int) reg.invoke(null, policy);
            } catch (NoSuchMethodException e) {
                AudioManager am = (AudioManager) fake().getSystemService(Context.AUDIO_SERVICE);
                res = (int) AudioManager.class.getMethod("registerAudioPolicy", polC).invoke(am, policy);
            }
            if (res != 0) { policy = null; throw new IllegalStateException("registerAudioPolicy returned " + res); }

            rec = (AudioRecord) polC.getMethod("createAudioRecordSink", mixC).invoke(policy, mix);
            if (rec == null || rec.getState() != AudioRecord.STATE_INITIALIZED) throw new IllegalStateException("mix AudioRecord not initialised");
            return new Object[]{policy, rec};
        } catch (Throwable t) {
            if (rec != null) rec.release();
            unregister(policy);
            throw t;
        }
    }

    private static final int[] MEDIA_USAGES = {AudioAttributes.USAGE_MEDIA, AudioAttributes.USAGE_GAME, AudioAttributes.USAGE_UNKNOWN};
    private static final int[] VOICE_USAGES = {AudioAttributes.USAGE_VOICE_COMMUNICATION};

    private static void playback(int excludeUid, OutputStream out) throws Exception {
        if (Build.VERSION.SDK_INT < 33) { out.write("ERR needs Android 13+\n".getBytes()); out.flush(); return; }
        Object[] pr;
        try {
            // never capture Jarvis itself (its replies, web page sounds) — listening memory pauses then anyway
            pr = mixRecord(MEDIA_USAGES, "ROUTE_FLAG_LOOP_BACK_RENDER", excludeUid, false);
            ((AudioRecord) pr[1]).startRecording();
        } catch (Throwable t) {
            String m = cause(t);
            log("play: " + m);
            out.write(("ERR " + m.replace('\n', ' ') + "\n").getBytes());
            out.flush();
            return;
        }
        AudioRecord rec = (AudioRecord) pr[1];
        log("play: capturing device playback");
        out.write("OK\n".getBytes());
        out.flush();
        try { pump(rec, out); }
        finally {
            try { rec.stop(); } catch (Exception ignored) {}
            rec.release();
            unregister(pr[0]);
            log("play: policy released");
        }
    }

    // ---------------- meetings / VoIP apps: the far side ----------------

    /** Plays the meeting sound straight back (loop method): same usage, so same route (earpiece / speaker / headset) and volume. */
    private static AudioTrack replayTrack() {
        int min = AudioTrack.getMinBufferSize(48000, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_16BIT);
        AudioTrack.Builder b = new AudioTrack.Builder()
                .setAudioAttributes(new AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_VOICE_COMMUNICATION)
                        .setContentType(AudioAttributes.CONTENT_TYPE_SPEECH).build())
                .setAudioFormat(new AudioFormat.Builder().setEncoding(AudioFormat.ENCODING_PCM_16BIT).setSampleRate(48000)
                        .setChannelMask(AudioFormat.CHANNEL_OUT_STEREO).build())
                .setBufferSizeInBytes(Math.max(min * 2, 48000 * 4 * 80 / 1000))   // >= 80 ms
                .setTransferMode(AudioTrack.MODE_STREAM);
        if (Build.VERSION.SDK_INT >= 26) b.setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY);
        AudioTrack t = b.build();
        if (t.getState() != AudioTrack.STATE_INITIALIZED) { t.release(); throw new IllegalStateException("replay AudioTrack not initialised"); }
        return t;
    }

    private static volatile String voipState = "";

    private static void voip(String mode, OutputStream out) throws Exception {
        if (Build.VERSION.SDK_INT < 33) { out.write("ERR needs Android 13+\n".getBytes()); out.flush(); return; }
        Object[] pr = null;
        String method = null;
        StringBuilder errs = new StringBuilder();
        AudioTrack back = null;
        if (!mode.equals("loop")) {
            try { pr = mixRecord(VOICE_USAGES, "ROUTE_FLAG_LOOP_BACK_RENDER", -1, true); method = "render"; }
            catch (Throwable t) { errs.append("render: ").append(cause(t)).append("; "); }
        }
        if (pr == null && !mode.equals("render")) {
            try {
                back = replayTrack();      // first: without it the owner would not hear the meeting
                pr = mixRecord(VOICE_USAGES, "ROUTE_FLAG_LOOP_BACK", Process.myUid(), false);
                method = "loop";
            } catch (Throwable t) {
                errs.append("loop: ").append(cause(t));
                if (back != null) { back.release(); back = null; }
            }
        }
        if (pr == null) {
            log("voip: " + errs);
            out.write(("ERR " + errs.toString().replace('\n', ' ') + "\n").getBytes());
            out.flush();
            return;
        }
        AudioRecord rec = (AudioRecord) pr[1];
        try {
            if (back != null) back.play();
            rec.startRecording();
            log("voip: capturing (" + method + ")");
            out.write(("OK " + method + "\n").getBytes());
            out.flush();
            pumpVoip(rec, back, out);
        } finally {
            try { rec.stop(); } catch (Exception ignored) {}
            rec.release();
            unregister(pr[0]);     // the meeting sound goes back to its normal route at once
            if (back != null) { try { back.stop(); } catch (Exception ignored) {} back.release(); }
            log("voip: released (" + method + ")");
        }
    }

    /**
     * 48 kHz stereo from the mix -> (loop) straight back to the speaker, never waiting for Jarvis -> 16 kHz mono to the
     * socket through a small queue (dropped when Jarvis is slow, so the sound the owner hears never stutters).
     */
    private static void pumpVoip(AudioRecord rec, AudioTrack back, OutputStream out) {
        final java.util.concurrent.ArrayBlockingQueue<byte[]> q = new java.util.concurrent.ArrayBlockingQueue<>(100);
        final boolean[] closed = {false};
        Thread w = new Thread(() -> {
            try {
                while (!closed[0]) {
                    byte[] b = q.poll(500, java.util.concurrent.TimeUnit.MILLISECONDS);
                    if (b == null) continue;
                    out.write(b);
                    out.flush();
                }
            } catch (Exception e) { log("voip: stream stopped (" + e.getMessage() + ")"); }
            closed[0] = true;
        });
        w.setDaemon(true);
        w.start();
        short[] in = new short[960 * 2];
        long frames = 0, dropped = 0;
        while (!closed[0]) {
            int n = rec.read(in, 0, in.length, AudioRecord.READ_BLOCKING);
            if (n < 0) { log("voip: read error " + n); break; }
            if (back != null && n > 0) back.write(in, 0, n, AudioTrack.WRITE_NON_BLOCKING);
            byte[] o = new byte[(n / 6) * 2];
            int k = 0;
            for (int i = 0; i + 6 <= n; i += 6) {
                int v = (in[i] + in[i + 1] + in[i + 2] + in[i + 3] + in[i + 4] + in[i + 5]) / 6;
                o[k++] = (byte) v;
                o[k++] = (byte) (v >> 8);
            }
            if (!q.offer(o)) dropped++;
            frames++;
            if (frames % 3000 == 0) voipState = "frames " + frames + " dropped " + dropped;
        }
        closed[0] = true;
    }

    /** Audio mode + who plays / records right now (shell sees real uids). */
    @SuppressLint("PrivateApi")
    private static org.json.JSONObject who() throws Exception {
        org.json.JSONObject r = new org.json.JSONObject();
        AudioManager am = (AudioManager) fake().getSystemService(Context.AUDIO_SERVICE);
        r.put("mode", am.getMode());
        org.json.JSONArray pl = new org.json.JSONArray();
        for (android.media.AudioPlaybackConfiguration c : am.getActivePlaybackConfigurations()) {
            org.json.JSONObject o = new org.json.JSONObject();
            int uid = -1;
            try { uid = (int) c.getClass().getMethod("getClientUid").invoke(c); } catch (Throwable ignored) {}
            o.put("uid", uid).put("usage", c.getAudioAttributes().getUsage()).put("pkgs", pkgs(uid));
            try { o.put("state", (int) c.getClass().getMethod("getPlayerState").invoke(c)); } catch (Throwable ignored) {}
            try { o.put("flags", c.getAudioAttributes().getFlags()); } catch (Throwable ignored) {}
            pl.put(o);
        }
        r.put("players", pl);
        org.json.JSONArray rl = new org.json.JSONArray();
        for (android.media.AudioRecordingConfiguration c : am.getActiveRecordingConfigurations()) {
            org.json.JSONObject o = new org.json.JSONObject();
            int uid = -1;
            try { uid = (int) c.getClass().getMethod("getClientUid").invoke(c); } catch (Throwable ignored) {}
            o.put("uid", uid).put("source", c.getClientAudioSource()).put("pkgs", pkgs(uid));
            try { o.put("silenced", c.isClientSilenced()); } catch (Throwable ignored) {}
            rl.put(o);
        }
        r.put("recorders", rl);
        r.put("voip", voipState);
        return r;
    }

    private static final java.util.Map<Integer, org.json.JSONArray> pkgCache = new java.util.HashMap<>();
    private static org.json.JSONArray pkgs(int uid) {
        org.json.JSONArray a = new org.json.JSONArray();
        if (uid < 0) return a;
        synchronized (pkgCache) { if (pkgCache.containsKey(uid)) return pkgCache.get(uid); }
        try {
            String[] p = fake().getPackageManager().getPackagesForUid(uid);
            if (p != null) for (String x : p) a.put(x);
        } catch (Throwable t) {
            try {
                java.lang.Process pr = new ProcessBuilder("/system/bin/cmd", "package", "list", "packages", "--uid", String.valueOf(uid)).redirectErrorStream(true).start();
                for (String l : new String(readAll(pr.getInputStream()), StandardCharsets.UTF_8).split("\n")) {
                    l = l.trim();
                    if (l.startsWith("package:")) a.put(l.substring(8).split(" ")[0]);
                }
                pr.waitFor();
            } catch (Throwable ignored) {}
        }
        synchronized (pkgCache) { pkgCache.put(uid, a); }
        return a;
    }

    /** Diagnostics: every way to get the meeting sound, tried on what plays right now; levels per method. */
    @SuppressLint("MissingPermission")
    private static org.json.JSONObject probe(double sec) throws Exception {
        org.json.JSONObject r = who();
        org.json.JSONObject perm = new org.json.JSONObject();
        for (String p : new String[]{"CAPTURE_AUDIO_OUTPUT", "CAPTURE_VOICE_COMMUNICATION_OUTPUT", "CAPTURE_MEDIA_OUTPUT", "MODIFY_AUDIO_ROUTING", "RECORD_AUDIO", "MODIFY_PHONE_STATE"}) {
            try { perm.put(p, fake().checkPermission("android.permission." + p, Process.myPid(), Process.myUid()) == 0); }
            catch (Throwable t) { perm.put(p, cause(t)); }
        }
        r.put("perm", perm);
        org.json.JSONObject m = new org.json.JSONObject();
        String[] names = {"render", "loop", "media", "downlink", "voicecall", "recognition", "unprocessed", "submix", "mic"};
        for (String name : names) {
            org.json.JSONObject o = new org.json.JSONObject();
            Object policy = null; AudioRecord rec = null; AudioTrack back = null;
            try {
                switch (name) {
                    case "render": { Object[] pr = mixRecord(VOICE_USAGES, "ROUTE_FLAG_LOOP_BACK_RENDER", -1, true); policy = pr[0]; rec = (AudioRecord) pr[1]; break; }
                    case "loop": { back = replayTrack(); Object[] pr = mixRecord(VOICE_USAGES, "ROUTE_FLAG_LOOP_BACK", Process.myUid(), false); policy = pr[0]; rec = (AudioRecord) pr[1]; break; }
                    case "media": { Object[] pr = mixRecord(MEDIA_USAGES, "ROUTE_FLAG_LOOP_BACK_RENDER", -1, false); policy = pr[0]; rec = (AudioRecord) pr[1]; break; }
                    default: {
                        int src = name.equals("downlink") ? 3 : name.equals("voicecall") ? 4 : name.equals("recognition") ? 6 : name.equals("unprocessed") ? 9 : name.equals("submix") ? 8 : 1;
                        rec = plainRecord(src);
                    }
                }
                if (back != null) back.play();
                rec.startRecording();
                short[] in = new short[960 * 2];
                long sum = 0, cnt = 0; int peak = 0, nonzero = 0;
                long end = System.currentTimeMillis() + (long) (sec * 1000);
                while (System.currentTimeMillis() < end) {
                    int n = rec.read(in, 0, in.length, AudioRecord.READ_BLOCKING);
                    if (n < 0) throw new IOException("read error " + n);
                    if (back != null && n > 0) back.write(in, 0, n, AudioTrack.WRITE_NON_BLOCKING);
                    for (int i = 0; i < n; i++) { int v = in[i]; sum += (long) v * v; cnt++; if (v != 0) nonzero++; peak = Math.max(peak, Math.abs(v)); }
                }
                o.put("ok", true).put("rms", cnt > 0 ? (int) Math.sqrt((double) sum / cnt) : 0).put("peak", peak).put("nonzero", nonzero).put("samples", cnt);
                try { o.put("silenced", rec.getActiveRecordingConfiguration() != null && rec.getActiveRecordingConfiguration().isClientSilenced()); } catch (Throwable ignored) {}
            } catch (Throwable t) {
                o.put("ok", false).put("err", cause(t));
            } finally {
                if (rec != null) { try { rec.stop(); } catch (Throwable ignored) {} rec.release(); }
                unregister(policy);
                if (back != null) { try { back.stop(); } catch (Throwable ignored) {} back.release(); }
            }
            m.put(name, o);
        }
        r.put("methods", m);
        return r;
    }

    @SuppressLint("MissingPermission")
    private static AudioRecord plainRecord(int source) throws Exception {
        AudioFormat fmt = new AudioFormat.Builder().setEncoding(AudioFormat.ENCODING_PCM_16BIT).setSampleRate(48000)
                .setChannelMask(AudioFormat.CHANNEL_IN_STEREO).build();
        int min = AudioRecord.getMinBufferSize(48000, AudioFormat.CHANNEL_IN_STEREO, AudioFormat.ENCODING_PCM_16BIT);
        AudioRecord.Builder b = new AudioRecord.Builder();
        if (Build.VERSION.SDK_INT >= 31) b.setContext(fake());
        b.setAudioSource(source).setAudioFormat(fmt).setBufferSizeInBytes(Math.max(8 * min, 48000));
        AudioRecord rec = b.build();
        if (rec.getState() != AudioRecord.STATE_INITIALIZED) { rec.release(); throw new IllegalStateException("AudioRecord not initialised (source " + source + ")"); }
        return rec;
    }

    /** Self-update of Jarvis (only its own package; Android refuses an APK signed with another key). */
    private static String install(String path) {
        try {
            if (!path.endsWith(".apk") || path.contains("..") || !(path.startsWith("/storage/emulated/0/Android/data/" + APP + "/") || path.startsWith("/sdcard/Android/data/" + APP + "/")))
                return "ERR path not allowed";
            android.content.pm.PackageInfo pi = null;
            try { pi = fake().getPackageManager().getPackageArchiveInfo(path, 0); } catch (Throwable t) { log("install: archive info: " + cause(t)); }
            if (pi == null || !APP.equals(pi.packageName)) return "ERR not a Jarvis APK";
            final String tmp = "/data/local/tmp/jarvis-update.apk";
            java.lang.Process cp = new ProcessBuilder("/system/bin/cp", path, tmp).redirectErrorStream(true).start();
            if (cp.waitFor() != 0) return "ERR copy failed: " + new String(readAll(cp.getInputStream()), StandardCharsets.UTF_8).trim();
            new Thread(() -> {
                try {
                    Thread.sleep(500);   // the reply reaches Jarvis before the installer stops it
                    java.lang.Process p = new ProcessBuilder("/system/bin/pm", "install", "-r", tmp).redirectErrorStream(true).start();
                    String o = new String(readAll(p.getInputStream()), StandardCharsets.UTF_8).trim();
                    log("install: exit " + p.waitFor() + " " + o);
                } catch (Throwable t) { log("install: " + cause(t)); }
                new java.io.File(tmp).delete();
            }).start();
            return "OK installing " + pi.versionName;
        } catch (Throwable t) { return "ERR " + cause(t); }
    }

    private static void unregister(Object policy) {
        if (policy == null) return;
        try {
            Class<?> polC = Class.forName("android.media.audiopolicy.AudioPolicy");
            try {
                Method m = AudioManager.class.getDeclaredMethod("unregisterAudioPolicyAsyncStatic", polC);
                m.setAccessible(true);
                m.invoke(null, policy);
            } catch (NoSuchMethodException e) {
                AudioManager am = (AudioManager) fake().getSystemService(Context.AUDIO_SERVICE);
                AudioManager.class.getMethod("unregisterAudioPolicy", polC).invoke(am, policy);
            }
        } catch (Throwable t) { log("play: unregister: " + cause(t)); }
    }

    private static String cause(Throwable t) {
        while (t instanceof java.lang.reflect.InvocationTargetException && t.getCause() != null) t = t.getCause();
        return t.getClass().getSimpleName() + ": " + t.getMessage();
    }

    // ---------------- scrcpy-style workarounds ----------------

    private static void workarounds() throws Exception {
        atClass = Class.forName("android.app.ActivityThread");
        Constructor<?> c = atClass.getDeclaredConstructor();
        c.setAccessible(true);
        at = c.newInstance();
        set(atClass, null, "sCurrentActivityThread", at);
        Field sys = atClass.getDeclaredField("mSystemThread");
        sys.setAccessible(true);
        sys.setBoolean(at, true);
        if (Build.VERSION.SDK_INT >= 31) {
            try {
                Class<?> cc = Class.forName("android.app.ConfigurationController");
                Class<?> internal = Class.forName("android.app.ActivityThreadInternal");
                Constructor<?> k = cc.getDeclaredConstructor(internal);
                k.setAccessible(true);
                set(atClass, at, "mConfigurationController", k.newInstance(at));
            } catch (Throwable t) { log("config controller: " + t); }
        }
        try {
            Class<?> bind = Class.forName("android.app.ActivityThread$AppBindData");
            Constructor<?> k = bind.getDeclaredConstructor();
            k.setAccessible(true);
            Object data = k.newInstance();
            ApplicationInfo ai = new ApplicationInfo();
            ai.packageName = SHELL;
            set(bind, data, "appInfo", ai);
            set(atClass, at, "mBoundApplication", data);
        } catch (Throwable t) { log("app info: " + t); }
        try {
            Application app = new Application();
            set(ContextWrapper.class, app, "mBase", fake());
            set(atClass, at, "mInitialApplication", app);
        } catch (Throwable t) { log("app context: " + t); }
    }

    private static void set(Class<?> cls, Object obj, String name, Object v) throws Exception {
        Field f = cls.getDeclaredField(name);
        f.setAccessible(true);
        f.set(obj, v);
    }

    private static Fake fakeCtx;
    private static synchronized Context fake() throws Exception {
        if (fakeCtx == null) {
            Method m = atClass.getDeclaredMethod("getSystemContext");
            fakeCtx = new Fake((Context) m.invoke(at));
        }
        return fakeCtx;
    }

    private static final class Fake extends ContextWrapper {
        Fake(Context base) { super(base); }
        @Override public String getPackageName() { return SHELL; }
        @Override public String getOpPackageName() { return SHELL; }
        @Override public Context getApplicationContext() { return this; }
        @Override public AttributionSource getAttributionSource() {
            return new AttributionSource.Builder(Process.SHELL_UID).setPackageName(SHELL).build();
        }
        @Override public int getDeviceId() { return 0; }
    }
}
