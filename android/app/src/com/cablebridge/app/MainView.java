package com.cablebridge.app;

import android.content.Context;
import android.graphics.Canvas;
import android.graphics.LinearGradient;
import android.graphics.Paint;
import android.graphics.Path;
import android.graphics.RadialGradient;
import android.graphics.RectF;
import android.graphics.Shader;
import android.graphics.Typeface;
import android.os.SystemClock;
import android.text.Layout;
import android.text.StaticLayout;
import android.text.TextPaint;
import android.text.TextUtils;
import android.view.MotionEvent;
import android.view.View;

import java.util.Locale;

/**
 * Owner-drawn main screen of the Android app (single custom View, no XML layouts).
 * Uses the same dark visual language as the PC client.
 */
public class MainView extends View {

    public interface Listener {
        void onPowerPressed();

        void onHelpPressed();

        void onModePressed(int mode);
    }

    // Palette (shared with the PC client).
    private static final int BG_TOP = 0xFF0B1220;
    private static final int BG_BOTTOM = 0xFF0C1527;
    private static final int TEXT_MAIN = 0xFFF1F5F9;
    private static final int TEXT_MUTED = 0xFF94A3B8;
    private static final int TEXT_DIM = 0xFF64748B;
    private static final int ACCENT = 0xFF38BDF8;
    private static final int ACCENT_LIGHT = 0xFF7DD3FC;
    private static final int GREEN = 0xFF34D399;
    private static final int RED = 0xFFF87171;
    private static final int AMBER = 0xFFFBBF24;
    private static final int CARD_BORDER = 0xFF1C2B46;
    private static final int DIVIDER = 0xFF1E2C46;

    private final float density;
    private final float scaledDensity;
    private final Listener listener;

    private final Paint fill = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final Paint stroke = new Paint(Paint.ANTI_ALIAS_FLAG);
    private final TextPaint text = new TextPaint(Paint.ANTI_ALIAS_FLAG);
    private final Typeface regular = Typeface.create("sans-serif", Typeface.NORMAL);
    private final Typeface medium = Typeface.create("sans-serif-medium", Typeface.NORMAL);
    private final RectF r = new RectF();
    private final Path path = new Path();

    // Layout in pixels (filled by computeLayout).
    private float left;
    private float contentW;
    private float u;
    private final RectF headerRect = new RectF();
    private final RectF modeRect = new RectF();
    private final RectF usbRect = new RectF();
    private final RectF btRect = new RectF();
    private final RectF statusRect = new RectF();
    private final RectF statsRect = new RectF();
    private final RectF footerRect = new RectF();
    private final RectF labelRect = new RectF();
    private final RectF hintRect = new RectF();
    private float btnCx;
    private float btnCy;
    private float btnR;
    private float ringR;
    private float glowR;
    private float touchR;

    // State snapshot.
    private int mode = TunnelState.TRANSPORT_USB;
    private int transport = TunnelState.TRANSPORT_USB;
    private int state = TunnelState.IDLE;
    private boolean btWaiting;
    private boolean btConnected;
    private boolean pcOnline;
    private boolean pcChecking;
    private String error;
    private long upBytes;
    private long downBytes;
    private long upSpeed;
    private long downSpeed;
    private boolean pressedPower;
    private boolean pressedHelp;
    private int pressedMode = -1;

    public MainView(Context context, Listener listener) {
        super(context);
        this.listener = listener;
        this.density = getResources().getDisplayMetrics().density;
        this.scaledDensity = getResources().getDisplayMetrics().scaledDensity;
        fill.setStyle(Paint.Style.FILL);
        stroke.setStyle(Paint.Style.STROKE);
        setClickable(true);
        setFocusable(true);
        setContentDescription("CableBridge");
    }

    /** Updates the displayed snapshot; redraws only when something actually changed. */
    public void setState(int mode, int transport, int state, boolean btWaiting, boolean btConnected,
                         boolean pcOnline, boolean pcChecking, String error,
                         long upBytes, long downBytes, long upSpeed, long downSpeed) {
        boolean changed = this.mode != mode
                || this.transport != transport
                || this.state != state
                || this.btWaiting != btWaiting
                || this.btConnected != btConnected
                || this.pcOnline != pcOnline
                || this.pcChecking != pcChecking
                || (error == null ? this.error != null : !error.equals(this.error))
                || this.upBytes != upBytes
                || this.downBytes != downBytes
                || this.upSpeed != upSpeed
                || this.downSpeed != downSpeed;
        if (!changed) {
            return;
        }
        this.mode = mode;
        this.transport = transport;
        this.state = state;
        this.btWaiting = btWaiting;
        this.btConnected = btConnected;
        this.pcOnline = pcOnline;
        this.pcChecking = pcChecking;
        this.error = error;
        this.upBytes = upBytes;
        this.downBytes = downBytes;
        this.upSpeed = upSpeed;
        this.downSpeed = downSpeed;
        invalidate();
    }

    /** Selected mode while idle, the transport of the running session otherwise. */
    private int shownMode() {
        return state == TunnelState.IDLE ? mode : transport;
    }

    private boolean isBluetoothMode() {
        return shownMode() == TunnelState.TRANSPORT_BLUETOOTH;
    }

    public boolean isAnimationNeeded() {
        return state == TunnelState.CONNECTING || state == TunnelState.STOPPING;
    }

    // ---------------------------------------------------------------- layout

    @Override
    protected void onSizeChanged(int w, int h, int oldw, int oldh) {
        super.onSizeChanged(w, h, oldw, oldh);
        computeLayout(w, h);
    }

    private void computeLayout(int w, int h) {
        float d = density;
        float margin = 18f * d;
        contentW = Math.max(100f, Math.min(w - 2f * margin, 520f * d));
        left = (w - contentW) / 2f;

        final float baseBlock = 546f * d;
        float k = 1f;
        float avail = h - 8f * d;
        if (avail < baseBlock) {
            k = Math.max(0.5f, avail / baseBlock);
        }
        u = d * k;

        float headerH = 40f * u;
        float modeH = 34f * u;
        float statusH = 130f * u;
        float btnArea = 116f * u;
        float labelH = 28f * u;
        float hintH = 20f * u;
        float statsH = 82f * u;
        float footerH = 32f * u;
        float g1 = 14f * u;
        float g1b = 10f * u;
        float g2 = 14f * u;
        float g3 = 10f * u;
        float g4 = 12f * u;

        float blockH = headerH + g1 + modeH + g1b + statusH + g2 + btnArea + labelH + hintH + g3 + statsH + g4 + footerH;
        float extra = h - blockH;
        float top = 12f * d + Math.max(0f, extra) * 0.32f;
        if (k >= 1f && extra > 0f) {
            float gapExtra = Math.min(14f * d, extra * 0.07f);
            g1 += gapExtra;
            g2 += gapExtra;
            g3 += gapExtra;
            g4 += gapExtra;
        }

        float y = top;
        headerRect.set(left, y, left + contentW, y + headerH);
        y += headerH + g1;
        modeRect.set(left, y, left + contentW, y + modeH);
        float half = contentW / 2f;
        usbRect.set(left, y, left + half, y + modeH);
        btRect.set(left + half, y, left + contentW, y + modeH);
        y += modeH + g1b;
        statusRect.set(left, y, left + contentW, y + statusH);
        y += statusH + g2;
        btnCx = w / 2f;
        btnCy = y + btnArea / 2f;
        btnR = 48f * u;
        ringR = 56f * u;
        glowR = 66f * u;
        touchR = 62f * u;
        y += btnArea;
        labelRect.set(left, y, left + contentW, y + labelH);
        y += labelH;
        hintRect.set(left, y, left + contentW, y + hintH);
        y += hintH + g3;
        statsRect.set(left, y, left + contentW, y + statsH);
        y += statsH + g4;
        footerRect.set(left, y, left + contentW, y + footerH);
    }

    // --------------------------------------------------------------- drawing

    @Override
    protected void onDraw(Canvas c) {
        int w = getWidth();
        int h = getHeight();
        if (w == 0 || h == 0) {
            return;
        }
        if (contentW == 0f) {
            computeLayout(w, h);
        }

        drawBackground(c, w, h);
        drawHeader(c);
        drawModeSwitch(c);
        drawStatusCard(c);
        drawStatsCard(c);
        drawPowerButton(c);
        drawHint(c);
        drawFooter(c);

        if (state == TunnelState.CONNECTING || state == TunnelState.STOPPING) {
            postInvalidateOnAnimation();
        }
    }

    private void drawBackground(Canvas c, int w, int h) {
        fill.setShader(new LinearGradient(0f, 0f, 0f, h, BG_TOP, BG_BOTTOM, Shader.TileMode.CLAMP));
        c.drawRect(0f, 0f, w, h, fill);
        fill.setShader(new RadialGradient(w * 0.28f, -h * 0.02f, w * 0.95f,
                new int[]{0x2638BDF8, 0x0038BDF8}, new float[]{0f, 1f}, Shader.TileMode.CLAMP));
        c.drawRect(0f, 0f, w, h, fill);
        fill.setShader(null);
    }

    private void drawHeader(Canvas c) {
        float badge = 40f * u;
        r.set(left, headerRect.centerY() - badge / 2f, left + badge, headerRect.centerY() + badge / 2f);
        drawLogoBadge(c, r);

        float tx = left + badge + 12f * u;
        r.set(tx, headerRect.top - 1f * u, left + contentW, headerRect.top + 21f * u);
        drawTextInRect(c, "CableBridge", r, TEXT_MAIN, Paint.Align.LEFT, sp(20f), medium, 0f);
        r.set(tx, headerRect.top + 20f * u, left + contentW, headerRect.bottom + 2f * u);
        drawTextInRect(c, "Интернет с ПК на телефон: USB и Bluetooth", r, TEXT_MUTED, Paint.Align.LEFT, sp(11.5f), regular, 0f);
    }

    /** Segmented USB / Bluetooth switch; can only be changed while the tunnel is idle. */
    private void drawModeSwitch(Canvas c) {
        boolean enabled = state == TunnelState.IDLE;
        float rad = 12f * u;
        fill.setShader(null);
        fill.setColor(0xFF0F1B30);
        c.drawRoundRect(modeRect, rad, rad, fill);
        stroke.setShader(null);
        stroke.setStrokeWidth(Math.max(1f, 1.2f * u));
        stroke.setColor(CARD_BORDER);
        c.drawRoundRect(modeRect, rad, rad, stroke);

        int selected = shownMode();
        drawModeSegment(c, usbRect, "USB", TunnelState.TRANSPORT_USB, selected == TunnelState.TRANSPORT_USB, enabled);
        drawModeSegment(c, btRect, "Bluetooth", TunnelState.TRANSPORT_BLUETOOTH,
                selected == TunnelState.TRANSPORT_BLUETOOTH, enabled);
    }

    private void drawModeSegment(Canvas c, RectF rect, String label, int modeId, boolean selected, boolean enabled) {
        float rad = 10f * u;
        float inset = 3f * u;
        r.set(rect.left + inset, rect.top + inset, rect.right - inset, rect.bottom - inset);
        boolean pressed = pressedMode == modeId;
        if (selected) {
            int alpha = enabled ? 255 : 170;
            fill.setShader(new LinearGradient(r.left, r.top, r.right, r.bottom,
                    withAlpha(0xFF0EA5E9, alpha), withAlpha(0xFF2563EB, alpha), Shader.TileMode.CLAMP));
            c.drawRoundRect(r, rad, rad, fill);
            fill.setShader(null);
        } else if (pressed) {
            fill.setColor(0x1AFFFFFF);
            c.drawRoundRect(r, rad, rad, fill);
        }
        int color = selected ? 0xFFFFFFFF : (enabled ? TEXT_MUTED : TEXT_DIM);
        drawTextInRect(c, label, r, color, Paint.Align.CENTER, sp(13f), selected ? medium : regular, 0f);
        // Small indicator that the transport is currently carrying traffic.
        if (selected && state != TunnelState.IDLE) {
            int dot = state == TunnelState.CONNECTED ? GREEN : (state == TunnelState.CONNECTING ? AMBER : TEXT_DIM);
            fill.setColor(dot);
            Paint.FontMetrics fm = text.getFontMetrics();
            float base = r.centerY() - (fm.ascent + fm.descent) / 2f;
            text.setTypeface(medium);
            text.setTextSize(sp(13f));
            text.setTextAlign(Paint.Align.LEFT);
            float textW = text.measureText(label);
            float dotX = r.centerX() + textW / 2f + 7f * u;
            c.drawCircle(dotX, base + fm.ascent * 0.42f, 2.6f * u, fill);
        }
    }



    private void drawLogoBadge(Canvas c, RectF b) {
        float rad = b.width() * 0.23f;
        fill.setShader(new LinearGradient(b.left, b.top, b.right, b.bottom,
                0xFF0E7490, 0xFF312E81, Shader.TileMode.CLAMP));
        c.drawRoundRect(b, rad, rad, fill);
        fill.setShader(null);

        stroke.setShader(null);
        stroke.setStrokeWidth(Math.max(1f, b.width() * 0.045f));
        stroke.setColor(0x37A5F3FC);
        c.drawCircle(b.centerX(), b.centerY(), b.width() * 0.33f, stroke);

        drawArrows(c, b, ACCENT, GREEN);
    }

    private void drawArrows(Canvas c, RectF b, int topColor, int bottomColor) {
        float w = b.width();
        float h = b.height();
        float x = b.left;
        float y = b.top;
        stroke.setStrokeWidth(w * 0.0625f);
        stroke.setStrokeCap(Paint.Cap.ROUND);
        stroke.setShader(null);
        fill.setShader(null);

        // Top arrow (left to right).
        stroke.setColor(topColor);
        c.drawLine(x + 0.315f * w, y + 0.404f * h, x + 0.60f * w, y + 0.404f * h, stroke);
        fill.setColor(topColor);
        path.reset();
        path.moveTo(x + 0.582f * w, y + 0.285f * h);
        path.lineTo(x + 0.732f * w, y + 0.404f * h);
        path.lineTo(x + 0.582f * w, y + 0.523f * h);
        path.close();
        c.drawPath(path, fill);

        // Bottom arrow (right to left).
        stroke.setColor(bottomColor);
        c.drawLine(x + 0.40f * w, y + 0.596f * h, x + 0.685f * w, y + 0.596f * h, stroke);
        fill.setColor(bottomColor);
        path.reset();
        path.moveTo(x + 0.418f * w, y + 0.477f * h);
        path.lineTo(x + 0.268f * w, y + 0.596f * h);
        path.lineTo(x + 0.418f * w, y + 0.715f * h);
        path.close();
        c.drawPath(path, fill);

        stroke.setStrokeCap(Paint.Cap.BUTT);
    }

    private boolean hasError() {
        return state == TunnelState.IDLE && error != null && !error.isEmpty();
    }

    private int stateColor() {
        if (state == TunnelState.CONNECTED) {
            return GREEN;
        }
        if (hasError()) {
            return RED;
        }
        if (state == TunnelState.CONNECTING || state == TunnelState.STOPPING) {
            return ACCENT;
        }
        return 0xFF64748B;
    }

    private String statusTitle() {
        switch (state) {
            case TunnelState.CONNECTING:
                if (isBluetoothMode() && btWaiting) {
                    return "Ожидание ПК…";
                }
                return "Подключение…";
            case TunnelState.CONNECTED:
                return "Подключено";
            case TunnelState.STOPPING:
                return "Отключение…";
            default:
                return hasError() ? "Ошибка подключения" : "VPN выключен";
        }
    }

    private String statusDetail() {
        switch (state) {
            case TunnelState.CONNECTING:
                if (isBluetoothMode()) {
                    if (btWaiting) {
                        return "Bluetooth включён. Запустите CableBridge на ПК с Bluetooth-режимом — ПК подключится сам.";
                    }
                    return "ПК на связи. Устанавливаю VPN-соединение через Bluetooth…";
                }
                return "Устанавливаю VPN-соединение с ПК…";
            case TunnelState.CONNECTED:
                if (isBluetoothMode()) {
                    return "Весь трафик телефона идёт через ПК по Bluetooth. Можно пользоваться интернетом.";
                }
                return "Весь трафик телефона идёт через ПК. Можно пользоваться интернетом.";
            case TunnelState.STOPPING:
                return "Завершаю работу туннеля…";
            default:
                if (hasError()) {
                    return error;
                }
                if (isBluetoothMode()) {
                    return "Нажмите кнопку, чтобы пустить интернет с ПК на телефон по Bluetooth.";
                }
                return "Нажмите кнопку, чтобы пустить интернет с ПК на телефон по USB.";
        }
    }

    private void drawStatusCard(Canvas c) {
        RectF card = statusRect;
        float rad = 18f * u;
        fill.setShader(new LinearGradient(card.left, card.top, card.left, card.bottom,
                0xFF14223A, 0xFF0E192C, Shader.TileMode.CLAMP));
        c.drawRoundRect(card, rad, rad, fill);
        fill.setShader(null);

        int sc = stateColor();
        boolean active = state != TunnelState.IDLE || hasError();
        stroke.setColor(active ? withAlpha(sc, 96) : CARD_BORDER);
        stroke.setStrokeWidth(Math.max(1f, 1.2f * u));
        c.drawRoundRect(card, rad, rad, stroke);

        float dotX = card.left + 25f * u;
        float dotY = card.top + 31f * u;
        fill.setColor(withAlpha(sc, 40));
        c.drawCircle(dotX, dotY, 11f * u, fill);
        fill.setColor(sc);
        c.drawCircle(dotX, dotY, 5.5f * u, fill);
        if (state == TunnelState.CONNECTING || state == TunnelState.STOPPING) {
            float phase = (SystemClock.uptimeMillis() % 1300L) / 1300f;
            stroke.setColor(withAlpha(sc, (int) (130f * (1f - phase))));
            stroke.setStrokeWidth(Math.max(1f, 1.4f * u));
            float pr = (8f + phase * 10f) * u;
            c.drawCircle(dotX, dotY, pr, stroke);
        }

        // Title
        r.set(card.left + 44f * u, card.top + 15f * u, card.right - 14f * u, card.top + 43f * u);
        drawTextInRect(c, statusTitle(), r, TEXT_MAIN, Paint.Align.LEFT, sp(16f), medium, 0f);

        // Detail: up to two lines with ellipsis.
        String detail = statusDetail();
        TextPaint dp = text;
        dp.setTypeface(regular);
        dp.setTextSize(sp(11.5f));
        dp.setLetterSpacing(0f);
        dp.setColor(TEXT_MUTED);
        dp.setTextAlign(Paint.Align.LEFT);
        int maxW = (int) Math.max(40f, card.width() - 44f * u - 16f * u);
        StaticLayout sl = StaticLayout.Builder.obtain(detail, 0, detail.length(), dp, maxW)
                .setAlignment(Layout.Alignment.ALIGN_NORMAL)
                .setLineSpacing(0f, 1.06f)
                .setIncludePad(false)
                .setMaxLines(2)
                .setEllipsize(TextUtils.TruncateAt.END)
                .build();
        c.save();
        c.translate(card.left + 44f * u, card.top + 44f * u);
        sl.draw(c);
        c.restore();

        // Divider
        stroke.setColor(DIVIDER);
        stroke.setStrokeWidth(Math.max(1f, u));
        float divY = card.top + 88f * u;
        c.drawLine(card.left + 20f * u, divY, card.right - 20f * u, divY, stroke);

        // Bottom row: PC link and VPN status.
        float labelBase = card.top + 101f * u;
        float valueBase = card.top + 119f * u;
        drawSmallLabel(c, "СВЯЗЬ С ПК", card.left + 22f * u, labelBase, Paint.Align.LEFT);
        drawSmallLabel(c, "VPN", card.right - 22f * u, labelBase, Paint.Align.RIGHT);

        String pcText;
        int pcColor;
        if (isBluetoothMode()) {
            if (state == TunnelState.CONNECTED || (state == TunnelState.CONNECTING && btConnected)) {
                pcText = "на связи";
                pcColor = GREEN;
            } else if (state == TunnelState.CONNECTING) {
                pcText = "ожидание…";
                pcColor = TEXT_DIM;
            } else {
                pcText = "не подключено";
                pcColor = hasError() ? RED : TEXT_DIM;
            }
        } else if (pcChecking && !pcOnline) {
            pcText = "проверка…";
            pcColor = TEXT_DIM;
        } else if (pcOnline) {
            pcText = "на связи";
            pcColor = GREEN;
        } else {
            pcText = "не найден";
            pcColor = RED;
        }
        text.setTypeface(medium);
        text.setTextSize(sp(13f));
        text.setLetterSpacing(0f);
        text.setColor(pcColor);
        text.setTextAlign(Paint.Align.LEFT);
        c.drawText(pcText, card.left + 22f * u, valueBase, text);

        String vpnText;
        int vpnColor;
        if (state == TunnelState.CONNECTED) {
            vpnText = "активен";
            vpnColor = GREEN;
        } else if (state == TunnelState.CONNECTING || state == TunnelState.STOPPING) {
            vpnText = "подключение…";
            vpnColor = ACCENT;
        } else {
            vpnText = "выключен";
            vpnColor = TEXT_DIM;
        }
        text.setColor(vpnColor);
        text.setTextAlign(Paint.Align.RIGHT);
        c.drawText(vpnText, card.right - 22f * u, valueBase, text);
    }

    private void drawStatsCard(Canvas c) {
        RectF card = statsRect;
        float rad = 18f * u;
        fill.setShader(new LinearGradient(card.left, card.top, card.left, card.bottom,
                0xFF121E34, 0xFF0E192C, Shader.TileMode.CLAMP));
        c.drawRoundRect(card, rad, rad, fill);
        fill.setShader(null);
        stroke.setColor(CARD_BORDER);
        stroke.setStrokeWidth(Math.max(1f, 1.2f * u));
        c.drawRoundRect(card, rad, rad, stroke);

        stroke.setColor(DIVIDER);
        stroke.setStrokeWidth(Math.max(1f, u));
        float cx = card.centerX();
        c.drawLine(cx, card.top + 14f * u, cx, card.bottom - 14f * u, stroke);

        float x1 = card.left + 20f * u;
        float x2 = cx + 18f * u;

        text.setLetterSpacing(0f);
        text.setTypeface(medium);
        text.setTextSize(sp(9.5f));
        text.setTextAlign(Paint.Align.LEFT);
        text.setColor(GREEN);
        c.drawText("↓  Принято", x1, card.top + 20f * u, text);
        text.setColor(ACCENT);
        c.drawText("↑  Отправлено", x2, card.top + 20f * u, text);

        text.setTypeface(medium);
        text.setTextSize(sp(19f));
        text.setColor(TEXT_MAIN);
        c.drawText(formatBytes(downBytes), x1, card.top + 46f * u, text);
        c.drawText(formatBytes(upBytes), x2, card.top + 46f * u, text);

        text.setTypeface(regular);
        text.setTextSize(sp(10.5f));
        text.setColor(TEXT_DIM);
        c.drawText(formatSpeed(downSpeed), x1, card.top + 65f * u, text);
        c.drawText(formatSpeed(upSpeed), x2, card.top + 65f * u, text);
    }

    private void drawPowerButton(Canvas c) {
        boolean connected = state == TunnelState.CONNECTED;
        boolean busy = state == TunnelState.CONNECTING || state == TunnelState.STOPPING;

        // Soft glow around the button.
        int glowColor = connected ? RED : ACCENT;
        fill.setShader(new RadialGradient(btnCx, btnCy, glowR,
                new int[]{withAlpha(glowColor, busy ? 36 : 86), withAlpha(glowColor, 0)},
                new float[]{0.42f, 1f}, Shader.TileMode.CLAMP));
        c.drawCircle(btnCx, btnCy, glowR, fill);
        fill.setShader(null);

        // Rings.
        if (busy) {
            stroke.setStrokeCap(Paint.Cap.ROUND);
            stroke.setStrokeWidth(Math.max(1.5f, 4f * u));
            stroke.setColor(withAlpha(ACCENT, 45));
            r.set(btnCx - ringR, btnCy - ringR, btnCx + ringR, btnCy + ringR);
            c.drawArc(r, 0f, 360f, false, stroke);
            stroke.setColor(ACCENT);
            float start = (SystemClock.uptimeMillis() * 0.36f) % 360f;
            c.drawArc(r, start, 84f, false, stroke);
            stroke.setStrokeCap(Paint.Cap.BUTT);
        } else {
            stroke.setStrokeWidth(Math.max(1.2f, 1.6f * u));
            stroke.setColor(withAlpha(connected ? GREEN : ACCENT, connected ? 110 : 44));
            c.drawCircle(btnCx, btnCy, ringR, stroke);
        }

        // Main circle with a diagonal gradient.
        float br = btnR * (pressedPower && !busy ? 0.96f : 1f);
        int c1;
        int c2;
        if (busy) {
            c1 = 0xFF243247;
            c2 = 0xFF111B2E;
        } else if (connected) {
            c1 = pressedPower ? 0xFFDC2626 : 0xFFF87171;
            c2 = pressedPower ? 0xFFB91C1C : 0xFFDC2626;
        } else {
            c1 = pressedPower ? 0xFF0284C7 : 0xFF38BDF8;
            c2 = pressedPower ? 0xFF1D4ED8 : 0xFF2563EB;
        }
        fill.setShader(new LinearGradient(btnCx - br, btnCy - br, btnCx + br, btnCy + br,
                c1, c2, Shader.TileMode.CLAMP));
        c.drawCircle(btnCx, btnCy, br, fill);
        fill.setShader(null);
        stroke.setStrokeWidth(Math.max(1f, 1.4f * u));
        stroke.setColor(0x40FFFFFF);
        c.drawCircle(btnCx, btnCy, br, stroke);

        // Power glyph.
        float gs = br / btnR;
        float gr = 17f * u * gs;
        float gcy = btnCy + 2.5f * u * gs;
        stroke.setStrokeWidth(7.5f * u * gs);
        stroke.setStrokeCap(Paint.Cap.ROUND);
        stroke.setColor(withAlpha(0xFFFFFFFF, busy ? 150 : 255));
        c.drawLine(btnCx, btnCy - 22f * u * gs, btnCx, btnCy - 1f * u * gs, stroke);
        r.set(btnCx - gr, gcy - gr, btnCx + gr, gcy + gr);
        c.drawArc(r, -56f, 292f, false, stroke);
        stroke.setStrokeCap(Paint.Cap.BUTT);

        // Label under the button.
        String label;
        int labelColor;
        if (state == TunnelState.CONNECTING) {
            label = "Подключение…";
            labelColor = TEXT_MUTED;
        } else if (state == TunnelState.STOPPING) {
            label = "Отключение…";
            labelColor = TEXT_MUTED;
        } else if (connected) {
            label = "Отключить";
            labelColor = TEXT_MAIN;
        } else {
            label = "Подключить";
            labelColor = TEXT_MAIN;
        }
        drawTextInRect(c, label, labelRect, labelColor, Paint.Align.CENTER, sp(17f), medium, 0f);
    }

    private void drawHint(Canvas c) {
        String hint;
        int color;
        if (state == TunnelState.CONNECTED) {
            hint = isBluetoothMode() ? "Трафик идёт через ПК по Bluetooth" : "Трафик идёт через ПК по USB";
            color = GREEN;
        } else if (state == TunnelState.CONNECTING) {
            if (isBluetoothMode()) {
                hint = btWaiting ? "Жду подключения ПК по Bluetooth…" : "Устанавливаю VPN-соединение…";
            } else {
                hint = "Устанавливаю VPN-соединение…";
            }
            color = TEXT_DIM;
        } else if (state == TunnelState.STOPPING) {
            hint = "Завершаю работу…";
            color = TEXT_DIM;
        } else if (hasError()) {
            hint = error;
            color = RED;
        } else if (isBluetoothMode()) {
            hint = "Нажмите, чтобы подключиться к ПК по Bluetooth";
            color = TEXT_MUTED;
        } else if (pcChecking && !pcOnline) {
            hint = "Ищу CableBridge на ПК…";
            color = TEXT_DIM;
        } else if (pcOnline) {
            hint = "ПК на связи — нажмите, чтобы подключиться";
            color = TEXT_MUTED;
        } else {
            hint = "ПК не найден — запустите CableBridge на ПК";
            color = AMBER;
        }

        TextPaint hp = text;
        hp.setTypeface(regular);
        hp.setTextSize(sp(11.5f));
        hp.setLetterSpacing(0f);
        hp.setColor(color);
        hp.setTextAlign(Paint.Align.CENTER);
        CharSequence shown = TextUtils.ellipsize(hint, hp, Math.max(20f, hintRect.width() - 8f * u),
                TextUtils.TruncateAt.END);
        Paint.FontMetrics fm = hp.getFontMetrics();
        float base = hintRect.centerY() - (fm.ascent + fm.descent) / 2f;
        c.drawText(shown, 0, shown.length(), hintRect.centerX(), base, hp);
    }

    private void drawFooter(Canvas c) {
        int linkColor = pressedHelp ? ACCENT_LIGHT : ACCENT;
        r.set(footerRect.left + 2f * u, footerRect.top, footerRect.right, footerRect.bottom);
        drawTextInRect(c, "Как подключить?  ›", r, linkColor, Paint.Align.LEFT, sp(13.5f), medium, 0f);
        drawTextInRect(c, "CableBridge 1.1.0", footerRect, 0xFF475569, Paint.Align.RIGHT, sp(11f), regular, 0f);
    }

    // ---------------------------------------------------------------- helpers

    private float sp(float value) {
        return value * scaledDensity * (u / density);
    }

    private static int withAlpha(int color, int alpha) {
        return (color & 0x00FFFFFF) | ((alpha & 0xFF) << 24);
    }

    private void drawTextInRect(Canvas c, String s, RectF rect, int color, Paint.Align align,
                                float sizePx, Typeface tf, float letterSpacing) {
        TextPaint p = text;
        p.setTypeface(tf);
        p.setTextSize(sizePx);
        p.setLetterSpacing(letterSpacing);
        p.setColor(color);
        p.setTextAlign(align);
        Paint.FontMetrics fm = p.getFontMetrics();
        float base = rect.centerY() - (fm.ascent + fm.descent) / 2f;
        float x = align == Paint.Align.CENTER ? rect.centerX() : (align == Paint.Align.RIGHT ? rect.right : rect.left);
        c.drawText(s, x, base, p);
    }

    private void drawSmallLabel(Canvas c, String s, float x, float baseline, Paint.Align align) {
        TextPaint p = text;
        p.setTypeface(medium);
        p.setTextSize(sp(8.5f));
        p.setLetterSpacing(0.07f);
        p.setColor(TEXT_DIM);
        p.setTextAlign(align);
        c.drawText(s, x, baseline, p);
    }

    private static String formatBytes(long bytes) {
        if (bytes < 1024) {
            return bytes + " Б";
        }
        double v = bytes / 1024.0;
        if (v < 1024) {
            return (v >= 100 ? String.format(Locale.ROOT, "%.0f", v) : String.format(Locale.getDefault(), "%.1f", v)) + " КБ";
        }
        v /= 1024.0;
        if (v < 1024) {
            return (v >= 100 ? String.format(Locale.ROOT, "%.0f", v) : String.format(Locale.getDefault(), "%.2f", v)) + " МБ";
        }
        v /= 1024.0;
        return String.format(Locale.getDefault(), "%.2f", v) + " ГБ";
    }

    private static String formatSpeed(long bytesPerSecond) {
        if (bytesPerSecond < 1024) {
            return bytesPerSecond + " Б/с";
        }
        double v = bytesPerSecond / 1024.0;
        if (v < 1024) {
            return (v >= 100 ? String.format(Locale.ROOT, "%.0f", v) : String.format(Locale.getDefault(), "%.1f", v)) + " КБ/с";
        }
        v /= 1024.0;
        return String.format(Locale.getDefault(), "%.2f", v) + " МБ/с";
    }

    // ------------------------------------------------------------------ touch

    private boolean inPower(float x, float y) {
        float dx = x - btnCx;
        float dy = y - btnCy;
        return dx * dx + dy * dy <= touchR * touchR;
    }

    private boolean inHelp(float x, float y) {
        float half = footerRect.left + footerRect.width() * 0.55f;
        return x >= footerRect.left - 8f * density && x <= half
                && y >= footerRect.top - 8f * density && y <= footerRect.bottom + 8f * density;
    }

    /** Returns the USB/Bluetooth segment under the point, or -1 when switching is unavailable. */
    private int modeAt(float x, float y) {
        if (state != TunnelState.IDLE) {
            return -1;
        }
        float slop = 6f * density;
        if (y < modeRect.top - slop || y > modeRect.bottom + slop) {
            return -1;
        }
        if (x >= usbRect.left && x <= usbRect.right) {
            return TunnelState.TRANSPORT_USB;
        }
        if (x >= btRect.left && x <= btRect.right) {
            return TunnelState.TRANSPORT_BLUETOOTH;
        }
        return -1;
    }

    @Override
    public boolean onTouchEvent(MotionEvent e) {
        switch (e.getActionMasked()) {
            case MotionEvent.ACTION_DOWN:
                pressedMode = modeAt(e.getX(), e.getY());
                if (pressedMode >= 0) {
                    pressedPower = false;
                    pressedHelp = false;
                    invalidate();
                    return true;
                }
                pressedPower = inPower(e.getX(), e.getY());
                pressedHelp = inHelp(e.getX(), e.getY());
                if (pressedPower || pressedHelp) {
                    invalidate();
                    return true;
                }
                return false;
            case MotionEvent.ACTION_MOVE: {
                boolean pp = pressedPower && inPower(e.getX(), e.getY());
                boolean ph = pressedHelp && inHelp(e.getX(), e.getY());
                int pm = pressedMode >= 0 && modeAt(e.getX(), e.getY()) == pressedMode ? pressedMode : -1;
                if (pp != pressedPower || ph != pressedHelp || pm != pressedMode) {
                    pressedPower = pp;
                    pressedHelp = ph;
                    pressedMode = pm;
                    invalidate();
                }
                return true;
            }
            case MotionEvent.ACTION_UP: {
                boolean pp = pressedPower && inPower(e.getX(), e.getY());
                boolean ph = pressedHelp && inHelp(e.getX(), e.getY());
                int clickedMode = -1;
                if (pressedMode >= 0 && modeAt(e.getX(), e.getY()) == pressedMode) {
                    clickedMode = pressedMode;
                }
                pressedPower = false;
                pressedHelp = false;
                pressedMode = -1;
                invalidate();
                if (pp) {
                    performClick();
                    listener.onPowerPressed();
                } else if (ph) {
                    performClick();
                    listener.onHelpPressed();
                } else if (clickedMode >= 0) {
                    performClick();
                    listener.onModePressed(clickedMode);
                }
                return true;
            }
            case MotionEvent.ACTION_CANCEL:
                pressedPower = false;
                pressedHelp = false;
                pressedMode = -1;
                invalidate();
                return true;
            default:
                return super.onTouchEvent(e);
        }
    }

    @Override
    public boolean performClick() {
        return super.performClick();
    }
}
