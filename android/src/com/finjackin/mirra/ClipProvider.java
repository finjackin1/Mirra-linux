package com.finjackin.mirra;

import android.content.ContentProvider;
import android.content.ContentValues;
import android.database.Cursor;
import android.database.MatrixCursor;
import android.net.Uri;
import android.os.Binder;
import android.os.ParcelFileDescriptor;
import android.os.Process;
import android.provider.OpenableColumns;

import java.io.File;
import java.io.FileNotFoundException;
import java.util.Arrays;
import java.util.Comparator;

/**
 * Imagens copiadas no PC, para colar no celular. O motor (shell, uid 2000) grava com
 * "content write --uri content://com.finjackin.mirra.clip/<nome>" e põe o endereço na área de transferência;
 * qualquer app pode ler (nome aleatório a cada cópia, não dá para adivinhar). Só o shell e o próprio Mirra gravam.
 */
public class ClipProvider extends ContentProvider {
    static final int MAX_ARQUIVOS = 3;

    @Override public boolean onCreate() { return true; }

    private File pasta() {
        File d = new File(getContext().getCacheDir(), "clip");
        if (!d.isDirectory()) d.mkdirs();
        return d;
    }

    private File arquivo(Uri uri) throws FileNotFoundException {
        String nome = uri.getLastPathSegment();
        if (nome == null || !nome.matches("[A-Za-z0-9_-]{8,64}\\.(png|jpg|gif|webp|bmp)")) throw new FileNotFoundException("nome invalido");
        return new File(pasta(), nome);
    }

    @Override
    public ParcelFileDescriptor openFile(Uri uri, String mode) throws FileNotFoundException {
        File f = arquivo(uri);
        if (mode.contains("w")) {
            int uid = Binder.getCallingUid();
            if (uid != 2000 && uid != Process.myUid() && uid != 0) throw new SecurityException("so o motor do Mirra grava aqui");
            limparAntigos();
            return ParcelFileDescriptor.open(f, ParcelFileDescriptor.MODE_WRITE_ONLY | ParcelFileDescriptor.MODE_CREATE | ParcelFileDescriptor.MODE_TRUNCATE);
        }
        if (!f.isFile()) throw new FileNotFoundException(f.getName());
        return ParcelFileDescriptor.open(f, ParcelFileDescriptor.MODE_READ_ONLY);
    }

    private void limparAntigos() {
        File[] fs = pasta().listFiles();
        if (fs == null || fs.length < MAX_ARQUIVOS) return;
        Arrays.sort(fs, new Comparator<File>() {
            @Override public int compare(File a, File b) { return Long.compare(a.lastModified(), b.lastModified()); }
        });
        for (int i = 0; i <= fs.length - MAX_ARQUIVOS; i++) fs[i].delete();
    }

    @Override
    public String getType(Uri uri) {
        String n = uri.getLastPathSegment();
        if (n == null) return null;
        if (n.endsWith(".png")) return "image/png";
        if (n.endsWith(".jpg")) return "image/jpeg";
        if (n.endsWith(".gif")) return "image/gif";
        if (n.endsWith(".webp")) return "image/webp";
        if (n.endsWith(".bmp")) return "image/bmp";
        return null;
    }

    @Override
    public Cursor query(Uri uri, String[] projection, String selection, String[] selectionArgs, String sortOrder) {
        File f;
        try { f = arquivo(uri); } catch (FileNotFoundException e) { return null; }
        String[] cols = projection != null ? projection : new String[]{OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE};
        MatrixCursor c = new MatrixCursor(cols, 1);
        Object[] linha = new Object[cols.length];
        for (int i = 0; i < cols.length; i++) {
            if (OpenableColumns.DISPLAY_NAME.equals(cols[i])) linha[i] = f.getName();
            else if (OpenableColumns.SIZE.equals(cols[i])) linha[i] = f.length();
        }
        c.addRow(linha);
        return c;
    }

    @Override public Uri insert(Uri uri, ContentValues values) { return null; }
    @Override public int delete(Uri uri, String selection, String[] selectionArgs) { return 0; }
    @Override public int update(Uri uri, ContentValues values, String selection, String[] selectionArgs) { return 0; }
}
