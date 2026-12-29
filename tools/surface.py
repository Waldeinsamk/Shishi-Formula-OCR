# SPDX-License-Identifier: AGPL-3.0-only
# 参数曲面网格生成器。运行 python surface.py 即可在脚本目录重新生成透明 SVG。
from pathlib import Path
import math
import numpy as np

# 取一条带三阶谐波起伏的闭合中心线，沿线放置逐步旋转的椭圆截面。
# 拟合画布时保留统一缩放，保证左右两端和上下轮廓留有呼吸空间。
W,H=224,135
U,V=68,22
du,dv=3,3
u,v=np.meshgrid(np.linspace(0,2*math.pi,U*du+1),np.linspace(0,2*math.pi,V*dv+1),indexing='ij')
phase=1.5*u+.65
r=1+.08*np.cos(2*u-.5)
a,b=.355*np.cos(v),.165*np.sin(v)
rho=r+a*np.cos(phase)-b*np.sin(phase)
x,y=rho*np.cos(u),rho*np.sin(u)
z=.22*np.sin(3*u+.6)+a*np.sin(phase)+b*np.cos(phase)
angle=.40
p=y*np.sin(angle)+z*np.cos(angle)
depth=-y*np.cos(angle)+z*np.sin(angle)
tilt=.11
x,y=x*np.cos(tilt)-p*np.sin(tilt),-x*np.sin(tilt)-p*np.cos(tilt)
scale=min((W-26)/np.ptp(x),(H-21)/np.ptp(y))
x=W/2+(x-(x.max()+x.min())/2)*scale
y=H/2+(y-(y.max()+y.min())/2)*scale

# 根据投影切向量的叉积区分表面朝向。背面的网格以较低的不透明度透出。
xu,xv=np.gradient(x)
yu,yv=np.gradient(y)
normal=xu*yv-yu*xv
front=normal*np.sign(normal[np.unravel_index(np.argmax(depth),depth.shape)])>=0
lines={}
def emit(xx,yy,mask,family):
    # 分段连接经纬线，尽可能保留平滑折线及前后交界处的连续性。
    for start,end in zip(cuts:=np.r_[0,np.flatnonzero(mask[:-1]!=mask[1:])+1,len(xx)-1],cuts[1:]):
        if end<=start:continue
        seg='M'+' '.join(f'{i:.2f},{j:.2f}' for i,j in zip(xx[start:end+1],yy[start:end+1]))
        lines.setdefault((bool(mask[start]),family),[]).append(seg)
for i in range(0,U*du,du):
    emit(x[i],y[i],front[i],0)
for j in range(0,V*dv,dv):
    emit(x[:,j],y[:,j],front[:,j],1)

# 所有路径共用同一画布渐变，避免各小段之间出现颜色跳变；图片完全没有底色。
svg=['<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 224 135" width="224" height="135" fill="none">',
     '<defs><linearGradient id="s" gradientUnits="userSpaceOnUse" x1="21" y1="94" x2="201" y2="39">',
     '<stop stop-color="#a292ff"/><stop offset=".38" stop-color="#7f8dff"/><stop offset=".68" stop-color="#4eadff"/><stop offset="1" stop-color="#61edfa"/>',
     '</linearGradient></defs><g stroke="url(#s)" stroke-linejoin="round" stroke-linecap="round">']
for key,alpha,width in [((False,0),.20,.46),((False,1),.26,.46),((True,0),.70,.59),((True,1),.93,.68)]:
    svg.append(f'<path stroke-width="{width}" opacity="{alpha}" d="{"".join(lines[key])}"/>')
svg.append('</g></svg>')
Path(__file__).with_name('surface.svg').write_text('\n'.join(svg),encoding='utf-8')
