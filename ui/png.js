// SPDX-License-Identifier: AGPL-3.0-only
// PNG 导出只使用本机的公式节点、数学字体和画布。窗口缩放和滚动位置与输出尺寸无关。
(()=>{
    'use strict';
    const panel=$('pngDialog'), view=$('pngView'), picture=$('pngPreview'), state=$('pngState');
    const save=$('pngSave'), size=$('pngSize');
    let css='', formula='', bitmap='', dpi=600, white=false, generation=0, writing=false;
    // 英文字母、数字与中文按论文习惯排版。大运算符和伸缩定界符保留 KaTeX 专用字形。
    const typography=String.raw`
      .pngSheet {font-family:"Times New Roman","SimSun",serif;line-height:1.2;color:#000;white-space:nowrap}
      .pngSheet .katex-display {margin:0;padding:0;display:block;width:max-content}
      .pngSheet .katex {font-size:1em}
      .pngSheet .letter {font-family:"Times New Roman","SimSun",serif}
      .pngSheet .han {font-family:"SimSun","Songti SC",serif}
    `;
    // 选项为本次会话保留。只有实际选择后才重新栅格化，切换背景复用干净的透明底图。
    function refreshOptions(){
        for(const [id,flag] of [['pngAlpha',!white],['pngWhite',white],['png300',dpi===300],['png600',dpi===600]]){
            $(id).setAttribute('aria-pressed',String(flag));
            $(id).disabled=writing;
        }
        view.classList.toggle('white',white);
        $('pngClose').disabled=$('pngCancel').disabled=writing;
        save.disabled=writing||!bitmap;
    }
    function displayError(message){
        state.textContent=message;
        state.hidden=false;
        picture.hidden=true;
        size.textContent='';
        bitmap='';
        refreshOptions();
    }

    // 在按目标字号排版的独立容器中量取整条公式，保留分式、根号和跨行内容。
    async function makeImage(text,quality,serial){
        const em=quality/6;
        const sheet=document.createElement('div');
        sheet.className='pngSheet';
        sheet.style.fontSize=em+'px';
        sheet.style.width='max-content';
        katex.render(text,sheet,{...options,output:'html'});
        for(const span of sheet.querySelectorAll('span')){
            if(span.childElementCount)continue;
            const content=span.textContent;
            if(/[\u3400-\u9fff]/.test(content))span.classList.add('han');
            else if(/^[A-Za-z0-9]+$/.test(content)&&span.matches('.mathnormal,.mathrm,.mord,.mop,.mathit,.mathbf,.textrm')&&
                !span.matches('.mathbb,.mathfrak,.mathcal,.mathscr,.mathsf,.mathtt'))span.classList.add('letter');
        }
        const box=document.createElement('div'), rules=document.createElement('style');
        box.style.cssText='position:fixed;left:0;top:0;opacity:0;pointer-events:none;z-index:-1;width:max-content;';
        rules.textContent=typography;
        box.append(rules,sheet);
        document.body.appendChild(box);
        let width,height;
        const guard=Math.ceil(em*.7);
        try{
            // 强制触发字形加载后再测量，避免初次导出时因字体未就绪而截掉尾部。
            sheet.getBoundingClientRect();
            await document.fonts.ready;
            if(serial!==generation)return;
            const rect=sheet.getBoundingClientRect();
            width=Math.ceil(Math.max(rect.width,sheet.scrollWidth))+guard*2;
            height=Math.ceil(Math.max(rect.height,sheet.scrollHeight))+guard*2;
        }finally{box.remove();}
        if(width>16384||height>16384||width*height>24000000)
            throw new Error(quality>300?'图片太大，请选择 300 dpi。':'图片太大，请分段导出。');

        // SVG 只装入由本地 KaTeX 生成的节点。以数据 URL 装载，不请求外部资源。
        const style=document.createElement('style');
        style.textContent=css+'\n'+typography;
        const xml=new XMLSerializer();
        const svg='<svg xmlns="http://www.w3.org/2000/svg" width="'+width+'" height="'+height+'">'+
            '<foreignObject x="0" y="0" width="'+width+'" height="'+height+'">'+
            '<div xmlns="http://www.w3.org/1999/xhtml" style="padding:'+guard+'px">'+xml.serializeToString(style)+xml.serializeToString(sheet)+'</div>'+
            '</foreignObject></svg>';
        const img=new Image();
        img.src='data:image/svg+xml;charset=utf-8,'+encodeURIComponent(svg);
        await img.decode();
        if(serial!==generation)return;
        const canvas=document.createElement('canvas');
        canvas.width=width;canvas.height=height;
        try{
            const ctx=canvas.getContext('2d',{willReadFrequently:true});
            ctx.drawImage(img,0,0);
            // 实际墨迹范围用于预报保存尺寸。文件模块会独立计算边界并写入 PNG 分辨率。
            const pixels=ctx.getImageData(0,0,width,height).data;
            let x0=width,y0=height,x1=-1,y1=-1;
            for(let y=0,k=3;y<height;y++)for(let x=0;x<width;x++,k+=4){
                if(pixels[k]===0)continue;
                if(x<x0)x0=x;if(x>x1)x1=x;if(y<y0)y0=y;if(y>y1)y1=y;
            }
            if(x1<x0)throw new Error('公式没有可见的内容，请检查输入。');
            if(x0===0||x1===width-1||y0===0||y1===height-1)
                throw new Error('公式超出可用尺寸，请降低分辨率或分段导出。');
            const margin=Math.round(quality/30);
            const data=canvas.toDataURL('image/png');
            if(data.length<32||data.length>32*1024*1024)throw new Error('图片过大，请降低分辨率。');
            if(serial!==generation)return;
            // 去掉测量用的安全边距，让用户看到与最终文件相同的四周留白。
            const pw=x1-x0+1+2*margin,ph=y1-y0+1+2*margin;
            const thumb=document.createElement('canvas');
            const factor=Math.min(1,1300/pw,420/ph);
            thumb.width=Math.max(1,Math.round(pw*factor));
            thumb.height=Math.max(1,Math.round(ph*factor));
            const pen=thumb.getContext('2d');
            pen.imageSmoothingQuality='high';
            pen.drawImage(canvas,x0-margin,y0-margin,pw,ph,0,0,thumb.width,thumb.height);
            picture.src=thumb.toDataURL('image/png');
            picture.hidden=false;state.hidden=true;
            size.textContent=pw+' × '+ph+' px';
            bitmap=data.split(',')[1];
            refreshOptions();
        }finally{canvas.width=canvas.height=0;}
    }
    // 每次切换分辨率使用新的序号，不会写出上一档或前一条公式的异步结果。
    async function prepare(){
        const serial=++generation;
        bitmap='';picture.hidden=true;state.hidden=false;
        state.textContent='正在排版…';size.textContent='';
        refreshOptions();
        if(!css){send('pngStyles');return;}
        try{await makeImage(formula,dpi,serial);}
        catch(e){
            if(serial===generation)displayError(e.name==='Error'?e.message:'图片生成失败，请检查公式与本地字体。');
        }
    }
    $('pngBtn').onclick=()=>{
        if(busy||!mathml||panel.open)return;
        formula=sourceTex();
        panel.showModal();
        prepare();
    };
    $('pngWhite').onclick=()=>{white=true;refreshOptions();};
    $('pngAlpha').onclick=()=>{white=false;refreshOptions();};
    for(const value of [300,600])$('png'+value).onclick=()=>{if(dpi!==value){dpi=value;prepare();}};
    // 只传递图片、背景和分辨率，文件路径由本机用户选择。
    save.onclick=()=>{
        if(!bitmap||writing)return;
        writing=true;refreshOptions();
        send('png',{image:bitmap,dpi,white});
    };
    panel.addEventListener('cancel',event=>{if(writing)event.preventDefault();});
    panel.addEventListener('close',()=>{
        if(panel.open)return;
        ++generation;bitmap=formula='';writing=false;
        picture.removeAttribute('src');
    });
    host.addEventListener('message',e=>{
        const msg=e.data;
        if(msg.kind==='pngStyles'){
            css=msg.css;
            if(panel.open)prepare();
        }else if(msg.kind==='pngDone'){
            panel.close();toast('PNG 已保存 · '+msg.w+' × '+msg.h+' px');
        }else if(msg.kind==='pngCancelled'){
            writing=false;refreshOptions();
        }else if(msg.kind==='pngError'){
            writing=false;
            if(!bitmap)displayError(msg.message);
            else{size.textContent=msg.message;refreshOptions();}
        }
    });
})();
