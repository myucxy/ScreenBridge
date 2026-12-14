package org.screenbridge.receiver;

import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.ServiceConnection;
import android.os.Bundle;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.Message;
import android.os.Messenger;
import android.os.RemoteException;
import android.view.Surface;
import android.view.SurfaceHolder;
import android.view.SurfaceView;
import java.util.function.Consumer;
import org.json.JSONObject;
import org.json.JSONException;

final class SecondaryPlayback implements ServiceConnection {
    private final Context context;
    private Messenger service;
    private boolean bound;
    private boolean sent;
    private ControlAgent.Playback current;
    private Surface surface;
    private Consumer<String> report;
    private Consumer<JSONObject> stats;

    private final Messenger replies=new Messenger(new Handler(Looper.getMainLooper(),message->{
        if(message.what!=SplitPlaybackService.REPORT && message.what!=SplitPlaybackService.STATS)return false;
        Bundle data=message.getData();
        if(current==null || !current.id().equals(data.getString("id")))return true;
        String result = data.getString("result", "failed");
        if (message.what == SplitPlaybackService.REPORT) report.accept(result);
        else try { stats.accept(new JSONObject(result)); } catch (JSONException ignored) { }
        return true;
    }));

    SecondaryPlayback(Context context){this.context=context;}

    void update(ControlAgent.Playback request, SurfaceView view, Consumer<String> report, Consumer<JSONObject> stats){
        stop();
        current=request;
        this.report=report;
        this.stats=stats;
        if(view!=null)view.getHolder().addCallback(new SurfaceHolder.Callback(){
            @Override public void surfaceCreated(SurfaceHolder holder){if(current==request){surface=holder.getSurface();sendStart();}}
            @Override public void surfaceChanged(SurfaceHolder holder,int format,int width,int height){ }
            @Override public void surfaceDestroyed(SurfaceHolder holder){if(current==request){report.accept("stopped");stop();}}
        });
        bound=context.bindService(new Intent(context,SplitPlaybackService.class),this,Context.BIND_AUTO_CREATE);
        if(!bound)report.accept("failed");
    }

    void stop(){
        if(service!=null)try{service.send(Message.obtain(null,SplitPlaybackService.STOP));}catch(RemoteException ignored){ }
        if(bound)context.unbindService(this);
        current=null;surface=null;service=null;report=null;stats=null;sent=bound=false;
    }

    @Override public void onServiceConnected(ComponentName name,IBinder binder){
        if(!bound)return;
        service=new Messenger(binder);sendStart();
    }
    @Override public void onServiceDisconnected(ComponentName name){
        service=null;
        if(current!=null)report.accept("failed");
    }

    private void sendStart(){
        var request=current;
        if(service==null||request==null||sent||!request.pairing()&&(surface==null||!surface.isValid()))return;
        try {
            var profile=new JSONObject().put("width",request.width()).put("height",request.height())
                .put("fps",request.fps()).put("bitrate_kbps",request.bitrate());
            if(request.performanceOverlay())profile.put("performance_overlay",true);
            var json=new JSONObject().put("id",request.id()).put("host",request.host()).put("peer",request.peer())
                .put("pin",request.pin()).put("port",request.port()).put("profile",profile);
            Message message=Message.obtain(null,SplitPlaybackService.START);
            Bundle data=new Bundle();data.putString("request",json.toString());data.putString("id",request.id());
            data.putParcelable("surface",surface);message.setData(data);message.replyTo=replies;
            service.send(message);sent=true;
        } catch(RemoteException|JSONException error){report.accept("failed");}
    }
}
