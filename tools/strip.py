# strip.py <video> <start seconds> <step ms> <count> <out> [columns] [width]: frames of a recording side by side.
import os,subprocess,sys
from PIL import Image
v,start,step,n,out=sys.argv[1],float(sys.argv[2]),float(sys.argv[3]),int(sys.argv[4]),sys.argv[5]
cols=int(sys.argv[6]) if len(sys.argv)>6 else 4; w=int(sys.argv[7]) if len(sys.argv)>7 else 480
ff=os.environ.get('LUMIO_FFMPEG','ffmpeg')
size=subprocess.run([ff.replace('ffmpeg.exe','ffprobe.exe'),'-v','error','-select_streams','v','-show_entries','stream=width,height','-of','csv=p=0',v],capture_output=True,text=True).stdout.strip().split(',')
W,H=int(size[0]),int(size[1]); h=int(w*H/W)//2*2
raw=subprocess.run([ff,'-v','error','-ss',str(max(0,start-0.5)),'-i',v,'-t',str(n*step/1000+1.2),'-vf',f'fps=120,scale={w}:{h}','-f','rawvideo','-pix_fmt','rgb24','-'],capture_output=True).stdout
f=len(raw)//(w*h*3); off=round(min(0.5,start)*120)
s=Image.new('RGB',(cols*(w+6),((n+cols-1)//cols)*(h+6)),(200,60,60))
for i in range(n):
    k=off+round(i*step*0.12)
    if k<f: s.paste(Image.frombytes('RGB',(w,h),raw[k*w*h*3:(k+1)*w*h*3]),((i%cols)*(w+6),(i//cols)*(h+6)))
s.save(out); print(s.size,f)
