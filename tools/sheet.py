# sheet.py <out> <height> <name>...: Android screenshots side by side
import sys
from PIL import Image
o,h=sys.argv[1],int(sys.argv[2]); ims=[Image.open(f'design/screens/android/{n}.png').convert('RGB') for n in sys.argv[3:]]; ims=[i.resize((int(i.width*h/i.height),h),Image.LANCZOS) for i in ims]
s=Image.new('RGB',(sum(i.width for i in ims)+10*(len(ims)-1),h),(128,128,128)); x=0
for i in ims: s.paste(i,(x,0)); x+=i.width+10
s.save(o); print(s.size)
