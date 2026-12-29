# motion.py <video> <approximate second>: finds where the picture starts to move near that time and how it moves.
import os,subprocess,sys
import numpy as np
v,t=sys.argv[1],float(sys.argv[2]); ff=os.environ.get('LUMIO_FFMPEG','ffmpeg'); b=max(0,t-0.9)
raw=subprocess.run([ff,'-v','error','-ss',str(b),'-i',v,'-t','1.9','-vf','fps=120,scale=160:106,format=gray','-f','rawvideo','-'],capture_output=True).stdout
a=np.frombuffer(raw,np.uint8).reshape(-1,106,160).astype(float); d=np.abs(np.diff(a,axis=0)).mean((1,2))
on=[i for i in range(len(d)-3) if d[i]>0.8 and max(d[i+1:i+4])>0.8]
s=on[0] if on else 0; e=max(i for i in range(len(d)) if d[i]>0.25) if on else 0
mv=d[s:e+1]; still=int((mv<0.02).sum())
print(f'start {b+s/120:.3f} s, moves for {(e-s)/0.12:.0f} ms, still frames inside {still}, biggest step {mv.max():.1f}')
