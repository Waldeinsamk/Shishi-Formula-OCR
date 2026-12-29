// SPDX-License-Identifier: AGPL-3.0-only
// 页面和本机程序只用结构化消息通信，图片与历史不进入网页存储。
'use strict';
const $ = id => document.getElementById(id);
const host = window.chrome.webview;
const send = (action,extra={}) => host.postMessage(JSON.stringify({action,...extra}));
const code=$('latex'), preview=$('preview');
let current=null, historyList=[], busy=false, mathml='', toastTimer=0;
// 只保留当前裁剪任务引用，失败后仍能从第一张原图重新框选。
let cropOrigin=null, retrying=false;
let scale=1, comparisonScale=1;
const options={displayMode:true,output:'htmlAndMathml',throwOnError:true,trust:false,
    strict:'ignore',maxSize:14,maxExpand:800};

// 所有提示按纯文本展示，不把识别字符串插入 HTML。
function toast(message, bad=false) {
    clearTimeout(toastTimer);
    $('toast').classList.toggle('bad',bad);
    $('toast').textContent=message;
    $('toast').hidden=false;
    toastTimer=setTimeout(()=>$('toast').hidden=true,bad?5200:2850);
}
function placeholder(message,bad=false){
    const span=document.createElement('span');
    span.className=bad?'issue':'placeholder';
    span.textContent=message;
    preview.replaceChildren(span);
}
// 允许从论文源文件粘贴单个带数学定界符的表达式。
function sourceTex(){
    const value=code.value.trim();
    for(const [a,b] of [['$$','$$'],['\\[','\\]'],['\\(','\\)'],['$','$']]){
        if(value.length>=a.length+b.length && value.startsWith(a)&&value.endsWith(b))
            return value.slice(a.length,-b.length).trim();
    }
    return value;
}
// 根据实际数学字形测量整式宽度，缩放只影响显示，不修改 MathML 或导出字号。
function sizeMath(el,available,base,ratio,availableHeight){
    const math=el.querySelector('.katex-display');
    if(!math||available<10)return;
    el.style.fontSize=base+'px';
    const box=math.getBoundingClientRect();
    const factor=Math.min(1,(available-18)/Math.max(1,box.width-12),
        availableHeight?Math.max(.45,(availableHeight-12)/Math.max(1,box.height-10)):1);
    el.style.fontSize=Math.max(6,base*factor*ratio)+'px';
}
function fitPreview(){
    if(!mathml)return;
    sizeMath(preview,preview.clientWidth,25,scale,preview.clientHeight);
    $('fit').textContent=scale===1?'适应':Math.round(scale*100)+'%';
    $('up').disabled=scale>=3;
    $('down').disabled=scale<=.5;
}
// 字体第一次加载后重新量取，窗口变化和侧栏收放也走同一入口。
new ResizeObserver(fitPreview).observe(preview);
document.fonts.addEventListener('loadingdone',()=>{fitPreview();fitCompare();});
function zoomBy(amount){
    scale=amount?Math.min(3,Math.max(.5,scale+amount)):1;
    fitPreview();
    if(!amount)preview.scrollTo(0,0);
}
$('down').onclick=()=>zoomBy(-.25);
$('up').onclick=()=>zoomBy(.25);
$('fit').onclick=()=>zoomBy(0);
// 高亮仅使用纯文本节点，输入层始终保存可编辑、可复制的原始 LaTeX。
function highlight(){
    const fragment=document.createDocumentFragment();
    const pattern=/\\(?:[a-zA-Z]+|.)|[{}[\]()]+|[=+^_&-]+|\d+(?:\.\d+)?/g;
    let at=0;
    const value=code.value;
    for(const token of value.matchAll(pattern)){
        fragment.append(value.slice(at,token.index));
        const part=document.createElement('span');
        part.className=token[0][0]==='\\'?'cmd':/^\d/.test(token[0])?'num':/^[{}[\]()]/.test(token[0])?'sym':'op';
        part.textContent=token[0];fragment.append(part);
        at=token.index+token[0].length;
    }
    fragment.append(value.slice(at)+'\n');
    $('tokens').replaceChildren(fragment);
    paintCode();
    syncEditor();
}
function syncEditor(){
    $('tokens').scrollTop=code.scrollTop;
    $('tokens').scrollLeft=code.scrollLeft;
}
code.addEventListener('scroll',syncEditor);
function render(){
    showQuality();
    highlight();
    const text=sourceTex();
    const changed=!!current?.raw && code.value!==current.raw;
    $('undoBtn').hidden=$('modified').hidden=!changed;
    $('status').className='';
    $('status').textContent='';
    mathml='';
    if(busy)placeholder(retrying?'正在调整图像并重新识别…':current?.clarity?'正在本机识别并交叉核对…':'正在检查图片清晰度…');
    else if(!text&&current?.failure)placeholder(current.failure,true);
    else if(!text)placeholder('公式将在这里显示');
    else {
        try {
            // 一次渲染同步产生屏幕显示与剪贴板信息，杜绝导出旧的公式。
            katex.render(text,preview,options);
            const math=preview.querySelector('math');
            if(!math)throw new Error('无法生成数学结构');
            mathml=new XMLSerializer().serializeToString(math);
            // 仅改动数学显示层，导出的 MathML、LaTeX 和 PNG 始终源自无色的正文。
            paintPreview(text,preview,reviewMarks());
            if(current?.raw&&!changed){
                $('status').className='ok';
                const state=current.active>0?current.review.choices[current.active].title:current.review?.state||
                    (current.wide?current.method+'识别':current.retried?'已重试，请核对':'已识别');
                $('status').textContent=state+' · '+(current.small?'小字请核对':current.ms+' ms');
                $('status').classList.toggle('pending',!!current.small||!!current.review&&current.review.state!=='双模型符号一致');
                $('status').title=current.small?'原图中的笔画较小。建议放大原文后重新截图，重点核对撇号、分式和偏导。':current.wide?'长公式请核对上下标、分数线和偏导符号':'';
            }else $('status').textContent='实时预览';
        }catch(e){
            const pos=Number.isInteger(e.position)?'第 '+(e.position+1)+' 个字符附近的':'';
            placeholder('暂时无法排版，请检查'+pos+'命令和括号。',true);
        }
    }
    // 可恢复的失败和无法排版的识别结果都可重新框选，手动修正后优先显示预览。
    $('cropBtn').hidden=busy||!current?.image||!!mathml||!(current.failure||current.raw&&!changed);
    $('copyTex').disabled=busy||!text;
    $('zoomTools').hidden=$('zoom').hidden=!mathml;
    $('recrop').hidden=busy||!current?.image||!!current?.failure;
    $('switchResult').hidden=busy||!current?.review;
    $('switchResult').querySelector('span').textContent='校对结果';
    $('issues').hidden=busy||!reviewMarks().length;
    $('issues').textContent=reviewMarks().length+' 处待核对';
    for(const id of ['wordBtn','mathBtn','saveBtn','pngBtn'])$(id).disabled=!mathml;
    $('reset').hidden=!current&&!code.value;
    $('reset').disabled=busy;
    fitPreview();
}

// 切换本次记录时保留手动校对的版本，最多保存十二幅缩略图。
function drawHistory(){
    $('recent').replaceChildren();
    $('clearHistory').hidden=!historyList.length;
    for(const item of historyList){
        const row=document.createElement('button'), img=new Image();
        img.src=item.image;
        img.alt='查看最近识别的公式';
        row.title='查看这次的识别结果';
        row.classList.toggle('selected',item===current);
        row.append(img);
        row.onclick=()=>{if(!busy){select(item);hideSide();}};
        $('recent').append(row);
    }
}
function select(item){
    current=item;
    scale=1;
    for(const sample of document.querySelectorAll('[data-sample]'))
        sample.classList.toggle('chosen',Number(sample.dataset.sample)===item?.sample);
    if(item)$('original').src=item.image;
    else $('original').removeAttribute('src');
    $('original').hidden=!item;
    $('empty').hidden=!!item;
    $('drop').classList.toggle('loaded',!!item);
    $('dimensions').textContent=item?item.w+' × '+item.h+' px':'';
    code.value=item?.edit||'';
    preview.scrollTo(0,0);
    code.scrollTo(0,0);
    render();
    drawHistory();
}
function setBusy(flag){
    busy=flag;
    code.readOnly=flag;
    document.querySelectorAll('[data-action],[data-sample],#clearHistory').forEach(b=>b.disabled=flag);
    render();
}

// 每次开始新任务先清空工作区，原图显示与识别结束分别处理。
host.addEventListener('message',e=>{
    const data=e.data;
    switch(data.kind){
        case 'init':
            $('shortcut').textContent=data.hotkey?'Ctrl + Alt + Q':'F8';
            $('snipHelp').textContent=(data.hotkey?'软件打开时，在任意窗口按 Ctrl + Alt + Q，或在拾式中按 F8。':'全局快捷键被占用，请在拾式窗口按 F8。')+
                '拖动框选，松开鼠标开始识别，按 Esc 或右键取消。也可以用系统截图后回到这里按 Ctrl + V。';
            break;
        case 'busy':
            hideSide();
            document.querySelectorAll('dialog[open]').forEach(d=>d.close());
            $('toast').hidden=true;
            retrying=false;
            setBusy(true);if(!cropOrigin)select(null);break;
        case 'source':select({...data,raw:'',edit:''});break;
        case 'quality':
            if(current){current.clarity=data;render();}
            break;
        case 'retrying':retrying=true;render();break;
        case 'result':
            if(!current)break;
            cropOrigin=null;
            current.raw=current.edit=data.latex;
            current.ms=data.ms;
            current.retried=!!data.retried;
            current.method=data.method;
            current.wide=!!data.wide;
            current.small=!!data.small;
            current.alternative=data.alternative;
            current.other=data.other;
            current.otherEdit=data.alternative;
            startReview(data.review);
            historyList=[current,...historyList].slice(0,12);
            setBusy(false);select(current);break;
        case 'failed':{
            // 裁剪后仍失败时还原完整图片，不能用更小的子图覆盖第一张原图。
            const original=cropOrigin||current;
            if(original){
                const full=original.full||(!cropOrigin&&data.image)||original.image;
                select({...original,full,failure:data.message,raw:'',edit:''});
            }
            cropOrigin=null;
            setBusy(false);
            if(!original)placeholder(data.message,true);
            break;
        }
        case 'error':cropOrigin=null;toast(data.message,true);break;
        case 'notice':toast(data.message);break;
    }
});

// 只把裁剪图层投影到窗口内，原图分辨率保持不变。调整窗口时按比例恢复选框。
const cropDialog=$('cropDialog'), stage=$('cropStage'), cropImage=$('cropImage'), box=$('cropBox');
let startPoint=null, region=null;
function fitCrop(){
    if(!cropDialog.open||!cropImage.naturalWidth)return;
    const ratio=Math.min(stage.clientWidth/cropImage.naturalWidth,stage.clientHeight/cropImage.naturalHeight);
    $('cropPlane').style.width=cropImage.naturalWidth*ratio+'px';
    $('cropPlane').style.height=cropImage.naturalHeight*ratio+'px';
}
new ResizeObserver(fitCrop).observe(stage);
cropImage.onload=fitCrop;
cropImage.onerror=()=>{if(cropDialog.open)$('cropSize').textContent='原图无法读取，请换图。';};

// 每次打开都使用本机内存中的原图，关闭时丢弃临时选框和弹窗对图片的引用。
function resetCrop(){
    startPoint=region=null;
    box.hidden=true;
    $('cropConfirm').disabled=true;
    $('cropSize').textContent='请先框选公式';
}
$('cropBtn').onclick=()=>{
    if(busy||!current?.image)return;
    resetCrop();
    cropImage.src=current.full||current.image;
    cropDialog.showModal();
    fitCrop();
};
$('recrop').onclick=()=>$('cropBtn').onclick();
cropDialog.addEventListener('close',()=>{
    if(cropDialog.open)return;
    resetCrop();
    cropImage.removeAttribute('src');
});

// 选择坐标按实际显示的图片换算成像素。允许从留白起拖或拖出窗口，也支持反向框选。
function cropPoint(e){
    const r=cropImage.getBoundingClientRect();
    const clip=t=>Math.max(0,Math.min(1,t));
    return {x:clip((e.clientX-r.left)/r.width),y:clip((e.clientY-r.top)/r.height)};
}
function markCrop(e){
    if(!startPoint||startPoint.id!==e.pointerId)return;
    const end=cropPoint(e), w=cropImage.naturalWidth, h=cropImage.naturalHeight;
    const x=Math.floor(Math.min(startPoint.x,end.x)*w), y=Math.floor(Math.min(startPoint.y,end.y)*h);
    const width=Math.ceil(Math.max(startPoint.x,end.x)*w)-x;
    const height=Math.ceil(Math.max(startPoint.y,end.y)*h)-y;
    region=width>=3&&height>=3?{x,y,width,height}:null;
    box.hidden=!region;
    $('cropConfirm').disabled=!region;
    $('cropSize').textContent=region?width+' × '+height+' px':'请扩大选区';
    Object.assign(box.style,{left:100*x/w+'%',top:100*y/h+'%',width:100*width/w+'%',height:100*height/h+'%'});
}
stage.onpointerdown=e=>{
    if(e.button!==0||startPoint||!cropImage.naturalWidth)return;
    e.preventDefault();
    resetCrop();
    startPoint={...cropPoint(e),id:e.pointerId};
    if(e.isTrusted)stage.setPointerCapture(e.pointerId);
};
stage.onpointermove=markCrop;
stage.onpointerup=e=>{
    if(startPoint?.id!==e.pointerId)return;
    markCrop(e);
    startPoint=null;
};
stage.onpointercancel=resetCrop;
stage.onlostpointercapture=()=>{if(startPoint)resetCrop();};

// 只在确认时复制选择的像素到临时画布，以 PNG 复用本机拖放识别入口。
$('cropConfirm').onclick=()=>{
    if(!region||busy||!current)return;
    const {x,y,width,height}=region;
    const canvas=document.createElement('canvas');
    try{
        canvas.width=width;
        canvas.height=height;
        canvas.getContext('2d').drawImage(cropImage,x,y,width,height,0,0,width,height);
        const image=canvas.toDataURL('image/png').split(',')[1];
        if(!image||image.length>32*1024*1024)throw new Error();
        cropOrigin=current;
        send('drop',{image});
        cropDialog.close();
    }catch(e){
        cropOrigin=null;
        $('cropSize').textContent='裁剪失败，请缩小选区。';
    }finally{
        canvas.width=canvas.height=0;
    }
};

// 支持拖放单张常见公式图片。通过 FileReader 在本机读取，拒绝任意网页或文本拖入。
function takeFile(file){
    if(!file||busy)return;
    if(!/^image\/(png|jpe?g|bmp|x-ms-bmp)$/i.test(file.type))return toast('请选择 PNG、JPG 或 BMP 图片。',true);
    if(file.size>24*1024*1024)return toast('图片超过 24 MB，请裁剪后再试。',true);
    const reader=new FileReader();
    reader.onload=()=>send('drop',{image:reader.result.split(',')[1]});
    reader.onerror=()=>toast('无法读取这张图片。',true);
    reader.readAsDataURL(file);
}
window.addEventListener('dragover',e=>{e.preventDefault();if(!document.querySelector('dialog[open]'))$('drop').classList.add('drag');});
window.addEventListener('dragleave',e=>{if(!e.relatedTarget)$('drop').classList.remove('drag');});
window.addEventListener('drop',e=>{
    e.preventDefault();$('drop').classList.remove('drag');
    if(document.querySelector('dialog[open]'))return;
    if(e.dataTransfer.files.length!==1)return toast('请一次拖入一张公式图片。',true);
    takeFile(e.dataTransfer.files[0]);
});

// 编辑框保持普通文本粘贴体验；收到截图文件时切换为图片识别。
document.addEventListener('paste',e=>{
    if(document.querySelector('dialog[open]'))return;
    if(e.clipboardData?.files.length){
        e.preventDefault();takeFile(e.clipboardData.files[0]);
    }else if(e.target!==code){
        e.preventDefault();send('paste');
    }
});
document.addEventListener('keydown',e=>{
    if(e.key==='Escape')hideSide();
    if(busy||document.querySelector('dialog[open]'))return;
    if(e.key==='F8'){e.preventDefault();if(!e.repeat)send('snip');}
    if(e.ctrlKey&&e.key.toLowerCase()==='v'&&e.target!==code){
        e.preventDefault();if(!e.repeat)send('paste');
    }
    if(e.ctrlKey&&e.key.toLowerCase()==='o'){e.preventDefault();if(!e.repeat)send('open');}
});
code.addEventListener('input',()=>{if(current){updatePositions(code.value);current.edit=code.value;}render();});
// 只还原当前候选，不清除其他候选的修订。
$('undoBtn').onclick=()=>{if(current){updatePositions(current.raw);code.value=current.edit=current.raw;render();}};
$('switchResult').onclick=()=>openReview(false);
$('issues').onclick=()=>openReview(true);
$('swapImage').onclick=()=>{if(current){current.enhanced=!current.enhanced;showQuality();}};
$('reviewDialog').addEventListener('close',()=>{
    // 快速重新打开时，上一轮延迟到达的关闭事件不能清除本轮内容。
    if($('reviewDialog').open)return;
    $('reviewImage').removeAttribute('src');$('reviewEnhanced').removeAttribute('src');
    $('reviewPicks').replaceChildren();$('markList').replaceChildren();
});
$('reset').onclick=()=>select(null);
$('clearHistory').onclick=()=>{historyList=[];drawHistory();};
document.querySelectorAll('[data-action]').forEach(b=>b.onclick=()=>send(b.dataset.action));
// 窄窗口通过抽屉选择示例与记录，选中时自动返回工作区。
function hideSide(){document.body.classList.remove('sideOpen');}
$('showSide').onclick=()=>{
    if(innerWidth<=920)document.body.classList.add('sideOpen');
    else document.body.classList.toggle('fold');
};
$('shade').onclick=hideSide;
document.querySelectorAll('[data-sample]').forEach(b=>b.onclick=()=>{hideSide();send('sample',{sample:Number(b.dataset.sample)});});

// 三类复制与文件保存总是以当前预览为准。
$('copyTex').onclick=()=>send('tex',{latex:sourceTex()});
for(const [id,action] of [['wordBtn','word'],['mathBtn','math'],['saveBtn','save']])
    $(id).onclick=()=>{if(mathml)send(action,{mathml,latex:sourceTex()});};
$('helpBtn').onclick=()=>$('helpDialog').showModal();
// 原图和预览共用横向滚动容器，在长公式核对时使用同一相对放大倍数。
function fitCompare(){
    if(!$('compare').open)return;
    const body=$('compareBody'),viewport=$('compareScroll');
    const width=viewport.clientWidth-3;
    body.style.width=Math.max(width,Math.floor(width*comparisonScale))+'px';
    const image=$('largeImage');
    if(current&&image.naturalWidth){
        const ratio=Math.min(1,(width-22)/image.naturalWidth,innerHeight*.30/image.naturalHeight);
        image.style.width=Math.floor(image.naturalWidth*ratio*comparisonScale)+'px';
    }
    sizeMath($('largeMath'),width,32,comparisonScale);
    $('compareFit').textContent=comparisonScale===1?'适应':Math.round(comparisonScale*100)+'%';
    $('smaller').disabled=comparisonScale<=1;
    $('larger').disabled=comparisonScale>=3;
    $('compareHint').hidden=comparisonScale<=1;
}
$('largeImage').onload=fitCompare;
window.addEventListener('resize',fitCompare);
function adjustCompare(step){
    comparisonScale=step?Math.min(3,Math.max(1,comparisonScale+step)):1;
    fitCompare();
    if(step===0)$('compareScroll').scrollTo(0,0);
}
$('smaller').onclick=()=>adjustCompare(-.5);
$('larger').onclick=()=>adjustCompare(.5);
$('compareFit').onclick=()=>adjustCompare(0);
$('zoom').onclick=()=>{
    $('largeSource').hidden=!current;
    if(current)$('largeImage').src=current.image;
    $('largeMath').replaceChildren(preview.firstElementChild.cloneNode(true));
    $('compare').showModal();
    adjustCompare(0);
};
document.querySelectorAll('[data-close]').forEach(b=>b.onclick=()=>b.closest('dialog').close());
$('compare').addEventListener('close',()=>{
    if($('compare').open)return;
    $('largeImage').removeAttribute('src');$('largeMath').replaceChildren();
});
// 界面初始化完成前不接受全局快捷键。
render();
send('ready');
