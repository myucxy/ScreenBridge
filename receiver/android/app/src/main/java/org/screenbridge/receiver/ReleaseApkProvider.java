package org.screenbridge.receiver;

import android.content.ContentProvider;
import android.content.ContentValues;
import android.content.Context;
import android.database.Cursor;
import android.database.MatrixCursor;
import android.net.Uri;
import android.os.ParcelFileDescriptor;
import android.provider.OpenableColumns;

import java.io.File;
import java.io.FileNotFoundException;

/** Gives only the Android installer temporary read access to the selected private APK. */
public final class ReleaseApkProvider extends ContentProvider {
    static boolean validTag(String tag) {
        return tag != null && tag.matches("v(?:0|[1-9][0-9]{0,8})\\.(?:0|[1-9][0-9]{0,8})\\.(?:0|[1-9][0-9]{0,8})");
    }

    static File apk(Context context, String tag) {
        if (!validTag(tag)) throw new IllegalArgumentException("Invalid release tag");
        return new File(context.getNoBackupFilesDir(), "receiver/updates/ScreenBridge-Receiver-" + tag.substring(1) + "-Android-arm64.apk");
    }

    static Uri uri(Context context, String tag) {
        if (!validTag(tag)) throw new IllegalArgumentException("Invalid release tag");
        return new Uri.Builder().scheme("content").authority(context.getPackageName() + ".updates").appendPath(tag).build();
    }

    private File resolve(Uri uri) {
        if (uri.getPathSegments().size() != 1) throw new IllegalArgumentException("Invalid release URI");
        return apk(java.util.Objects.requireNonNull(getContext()), uri.getLastPathSegment());
    }

    @Override public boolean onCreate() { return true; }

    @Override public String getType(Uri uri) { return "application/vnd.android.package-archive"; }

    @Override public ParcelFileDescriptor openFile(Uri uri, String mode) throws FileNotFoundException {
        if (!mode.equals("r")) throw new FileNotFoundException("Read-only APK");
        return ParcelFileDescriptor.open(resolve(uri), ParcelFileDescriptor.MODE_READ_ONLY);
    }

    @Override public Cursor query(Uri uri, String[] projection, String selection, String[] selectionArgs, String sortOrder) {
        File file = resolve(uri);
        String[] columns = projection == null ? new String[]{OpenableColumns.DISPLAY_NAME, OpenableColumns.SIZE} : projection;
        var cursor = new MatrixCursor(columns);
        var row = cursor.newRow();
        for (String column : columns) {
            row.add(switch (column) {
                case OpenableColumns.DISPLAY_NAME -> file.getName();
                case OpenableColumns.SIZE -> file.length();
                default -> null;
            });
        }
        return cursor;
    }

    @Override public Uri insert(Uri uri, ContentValues values) { throw new UnsupportedOperationException(); }
    @Override public int delete(Uri uri, String selection, String[] selectionArgs) { throw new UnsupportedOperationException(); }
    @Override public int update(Uri uri, ContentValues values, String selection, String[] selectionArgs) { throw new UnsupportedOperationException(); }
}
