package com.finjackin.mirra;

import android.app.Activity;
import android.content.pm.PackageManager;
import android.graphics.Color;
import android.graphics.ImageFormat;
import android.graphics.SurfaceTexture;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.hardware.camera2.CameraCaptureSession;
import android.hardware.camera2.CameraCharacteristics;
import android.hardware.camera2.CameraDevice;
import android.hardware.camera2.CameraManager;
import android.hardware.camera2.CaptureRequest;
import android.hardware.camera2.params.StreamConfigurationMap;
import android.media.Image;
import android.media.ImageReader;
import android.os.Bundle;
import android.os.Handler;
import android.os.HandlerThread;
import android.util.Size;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.Surface;
import android.view.TextureView;
import android.view.View;
import android.widget.Button;
import android.widget.FrameLayout;
import android.widget.LinearLayout;
import android.widget.TextView;
import android.widget.Toast;

import com.google.zxing.BinaryBitmap;
import com.google.zxing.DecodeHintType;
import com.google.zxing.PlanarYUVLuminanceSource;
import com.google.zxing.Result;
import com.google.zxing.common.HybridBinarizer;
import com.google.zxing.qrcode.QRCodeReader;

import java.nio.ByteBuffer;
import java.util.Arrays;
import java.util.EnumMap;
import java.util.Map;

/**
 * Lê o QR code que o Mirra do PC mostra ("Adicionar celular") e guarda a chave daquele PC (Pareamento).
 * Camera2 (câmera traseira) -> ImageReader YUV -> só o plano Y -> ZXing (PlanarYUVLuminanceSource + HybridBinarizer).
 */
public class LerQr extends Activity {
    private TextureView tela;
    private TextView aviso;
    private CameraDevice cam;
    private CameraCaptureSession sessao;
    private ImageReader leitor;
    private HandlerThread fio;
    private Handler h;
    private Size tam;
    private final QRCodeReader qr = new QRCodeReader();
    private final Map<DecodeHintType, Object> dicas = new EnumMap<>(DecodeHintType.class);
    private volatile boolean achou;
    private byte[] luz;

    @Override
    protected void onCreate(Bundle b) {
        super.onCreate(b);
        dicas.put(DecodeHintType.TRY_HARDER, Boolean.TRUE);
        FrameLayout raiz = new FrameLayout(this);
        raiz.setBackgroundColor(Color.BLACK);
        tela = new TextureView(this);
        raiz.addView(tela, new FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.MATCH_PARENT, Gravity.CENTER));

        LinearLayout baixo = new LinearLayout(this);
        baixo.setOrientation(LinearLayout.VERTICAL);
        baixo.setGravity(Gravity.CENTER_HORIZONTAL);
        int p = dp(20);
        baixo.setPadding(p, p, p, dp(32));
        GradientDrawable fundo = new GradientDrawable();
        fundo.setColor(Color.parseColor("#E60D0F14"));
        baixo.setBackground(fundo);
        aviso = new TextView(this);
        aviso.setText("Aponte para o QR code que aparece no Mirra do PC\n(Adicionar celular)");
        aviso.setTextColor(Color.parseColor("#F1F5F9"));
        aviso.setTextSize(TypedValue.COMPLEX_UNIT_SP, 15);
        aviso.setTypeface(Typeface.DEFAULT_BOLD);
        aviso.setGravity(Gravity.CENTER);
        baixo.addView(aviso);
        Button cancelar = new Button(this);
        cancelar.setText("Cancelar");
        cancelar.setAllCaps(false);
        cancelar.setTextColor(Color.parseColor("#0D0F14"));
        GradientDrawable gb = new GradientDrawable();
        gb.setColor(Color.parseColor("#38BDF8"));
        gb.setCornerRadius(dp(8));
        cancelar.setBackground(gb);
        LinearLayout.LayoutParams lp = new LinearLayout.LayoutParams(dp(160), dp(44));
        lp.topMargin = dp(14);
        baixo.addView(cancelar, lp);
        cancelar.setOnClickListener(new View.OnClickListener() { @Override public void onClick(View v) { finish(); } });
        raiz.addView(baixo, new FrameLayout.LayoutParams(FrameLayout.LayoutParams.MATCH_PARENT, FrameLayout.LayoutParams.WRAP_CONTENT, Gravity.BOTTOM));
        setContentView(raiz);
    }

    @Override
    protected void onResume() {
        super.onResume();
        if (checkSelfPermission("android.permission.CAMERA") != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(new String[] { "android.permission.CAMERA" }, 7);
            return;
        }
        comecar();
    }

    @Override
    public void onRequestPermissionsResult(int pedido, String[] perms, int[] res) {
        if (pedido != 7) return;
        if (res.length > 0 && res[0] == PackageManager.PERMISSION_GRANTED) comecar();
        else { Toast.makeText(this, "Sem a câmera não dá para ler o QR code", Toast.LENGTH_LONG).show(); finish(); }
    }

    @Override
    protected void onPause() {
        fechar();
        super.onPause();
    }

    private void comecar() {
        if (fio != null) return;
        fio = new HandlerThread("Mirra-Qr");
        fio.start();
        h = new Handler(fio.getLooper());
        if (tela.isAvailable()) abrir();
        else tela.setSurfaceTextureListener(new TextureView.SurfaceTextureListener() {
            @Override public void onSurfaceTextureAvailable(SurfaceTexture s, int w, int hh) { abrir(); }
            @Override public void onSurfaceTextureSizeChanged(SurfaceTexture s, int w, int hh) {}
            @Override public boolean onSurfaceTextureDestroyed(SurfaceTexture s) { return true; }
            @Override public void onSurfaceTextureUpdated(SurfaceTexture s) {}
        });
    }

    private void abrir() {
        try {
            CameraManager cm = (CameraManager) getSystemService(CAMERA_SERVICE);
            String id = null;
            for (String c : cm.getCameraIdList()) {
                Integer lado = cm.getCameraCharacteristics(c).get(CameraCharacteristics.LENS_FACING);
                if (lado != null && lado == CameraCharacteristics.LENS_FACING_BACK) { id = c; break; }
            }
            if (id == null) id = cm.getCameraIdList()[0];
            StreamConfigurationMap mapa = cm.getCameraCharacteristics(id).get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP);
            Size[] op = mapa.getOutputSizes(ImageFormat.YUV_420_888);
            // perto de 1280x720: nítido o bastante para o QR e leve para decodificar
            tam = op[0];
            for (Size s : op) if (Math.abs(s.getWidth() * s.getHeight() - 1280 * 720) < Math.abs(tam.getWidth() * tam.getHeight() - 1280 * 720) && s.getWidth() <= 1920) tam = s;
            ajustarTela();
            leitor = ImageReader.newInstance(tam.getWidth(), tam.getHeight(), ImageFormat.YUV_420_888, 2);
            leitor.setOnImageAvailableListener(new ImageReader.OnImageAvailableListener() {
                @Override public void onImageAvailable(ImageReader r) { decodificar(r); }
            }, h);
            cm.openCamera(id, new CameraDevice.StateCallback() {
                @Override public void onOpened(CameraDevice c) { cam = c; iniciarSessao(); }
                @Override public void onDisconnected(CameraDevice c) { c.close(); cam = null; }
                @Override public void onError(CameraDevice c, int e) { c.close(); cam = null; falhou("A câmera não abriu (" + e + ")"); }
            }, h);
        } catch (Throwable t) { falhou("A câmera não abriu: " + t.getMessage()); }
    }

    /** Em pé a imagem da câmera vem deitada: a área visível fica com a proporção trocada (sem esticar). */
    private void ajustarTela() {
        runOnUiThread(new Runnable() {
            @Override public void run() {
                int w = getWindow().getDecorView().getWidth();
                if (w <= 0) w = getResources().getDisplayMetrics().widthPixels;
                int hh = Math.round(w * (float) tam.getWidth() / tam.getHeight());
                tela.setLayoutParams(new FrameLayout.LayoutParams(w, hh, Gravity.CENTER));
            }
        });
    }

    private void iniciarSessao() {
        try {
            SurfaceTexture st = tela.getSurfaceTexture();
            st.setDefaultBufferSize(tam.getWidth(), tam.getHeight());
            final Surface previa = new Surface(st);
            final Surface ler = leitor.getSurface();
            cam.createCaptureSession(Arrays.asList(previa, ler), new CameraCaptureSession.StateCallback() {
                @Override public void onConfigured(CameraCaptureSession s) {
                    if (cam == null) return;
                    sessao = s;
                    try {
                        CaptureRequest.Builder r = cam.createCaptureRequest(CameraDevice.TEMPLATE_PREVIEW);
                        r.addTarget(previa);
                        r.addTarget(ler);
                        r.set(CaptureRequest.CONTROL_AF_MODE, CaptureRequest.CONTROL_AF_MODE_CONTINUOUS_PICTURE);
                        s.setRepeatingRequest(r.build(), null, h);
                    } catch (Throwable t) { falhou("A câmera parou: " + t.getMessage()); }
                }
                @Override public void onConfigureFailed(CameraCaptureSession s) { falhou("A câmera não começou"); }
            }, h);
        } catch (Throwable t) { falhou("A câmera não começou: " + t.getMessage()); }
    }

    private void decodificar(ImageReader r) {
        Image img = null;
        try {
            img = r.acquireLatestImage();
            if (img == null || achou) return;
            int w = img.getWidth(), hh = img.getHeight();
            Image.Plane y = img.getPlanes()[0];
            ByteBuffer bb = y.getBuffer();
            int passo = y.getRowStride();
            if (luz == null || luz.length != w * hh) luz = new byte[w * hh];
            for (int l = 0; l < hh; l++) { bb.position(l * passo); bb.get(luz, l * w, w); }
            Result res;
            try {
                res = qr.decode(new BinaryBitmap(new HybridBinarizer(new PlanarYUVLuminanceSource(luz, w, hh, 0, 0, w, hh, false))), dicas);
            } catch (Exception nada) { return; } finally { qr.reset(); }
            final String nome = Pareamento.lerQr(this, res.getText());
            runOnUiThread(new Runnable() {
                @Override public void run() {
                    if (nome == null) { aviso.setText("Este QR code não é do Mirra.\nUse o de \"Adicionar celular\" no Mirra do PC."); return; }
                    achou = true;
                    Toast.makeText(LerQr.this, "Pareado com " + nome, Toast.LENGTH_LONG).show();
                    setResult(RESULT_OK);
                    finish();
                }
            });
        } catch (Throwable t) {
            // quadro ruim: espera o próximo
        } finally { if (img != null) img.close(); }
    }

    private void falhou(final String m) {
        runOnUiThread(new Runnable() { @Override public void run() { aviso.setText(m); } });
    }

    private void fechar() {
        try { if (sessao != null) sessao.close(); } catch (Throwable ignored) {}
        try { if (cam != null) cam.close(); } catch (Throwable ignored) {}
        try { if (leitor != null) leitor.close(); } catch (Throwable ignored) {}
        sessao = null; cam = null; leitor = null;
        if (fio != null) { fio.quitSafely(); fio = null; }
    }

    private int dp(int v) {
        return Math.round(TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, v, getResources().getDisplayMetrics()));
    }
}
