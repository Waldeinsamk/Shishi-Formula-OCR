// SPDX-License-Identifier: AGPL-3.0-only
// 图片质量与模型复核只对当前会话生效。原图保持不变，裁剪和“对照”始终可查看原始像素。
function showQuality(){
    const q=current?.clarity,enhanced=!!q?.enhanced&&!!current?.enhanced;
    $('clarity').hidden=!q;
    $('sourceName').textContent=enhanced?'增强图片':'原始图片';
    $('swapImage').hidden=!q?.enhanced;
    if(!q)return;
    const level=q.level;
    $('clarity').className='quality'+level;
    $('clarity').textContent=level===0&&q.hint?'边缘不足':['清晰','轻微模糊','明显模糊','严重模糊'][level];
    $('clarity').title=q.hint||'已检查公式笔画的锐利程度。清晰不代表识别一定正确。';
    $('swapImage').querySelector('span').textContent=enhanced?'查看原图':'查看增强图';
    const image=enhanced?q.enhanced:current.image;
    if($('original').getAttribute('src')!==image)$('original').src=image;
}

// 每份模型候选都保留自己的编辑内容与核对位置，切换时不覆盖手动修改。
function startReview(review){
    if(!review?.choices?.length||!current)return;
    current.review=review;
    current.active=0;
    for(const entry of review.choices){
        entry.edit=entry.latex;
        entry.pending=entry.marks;
    }
    // 主结果无法排版时采用可渲染的候选，仍允许查看最初的模型结果。
    const index=review.choices.findIndex(entry=>{
        try{katex.renderToString(entry.latex,options);return true;}catch(_){return false;}
    });
    if(index>0){
        current.active=index;
        current.edit=current.raw=review.choices[index].latex;
    }
}
function reviewEntry(){return current?.review?.choices?.[current.active];}
function reviewMarks(){return reviewEntry()?.pending||[];}
function updatePositions(value){
    const item=reviewEntry();
    if(!item)return;
    // 通过共同的前后缀保留未触及的提示，手动改动过的范围不再重复标红。
    const old=item.edit;
    if(old===value)return;
    let a=0,b=0;
    while(a<old.length&&a<value.length&&old[a]===value[a])a++;
    while(b<old.length-a&&b<value.length-a&&old[old.length-1-b]===value[value.length-1-b])b++;
    item.pending=value===item.latex?item.marks:item.pending.flatMap(s=>{
        if(s.start+s.length<=a)return [s];
        if(s.start<old.length-b)return [];
        return [{...s,start:s.start+value.length-old.length}];
    }).filter(s=>value.slice(s.start,s.start+s.length)===s.token);
    item.edit=value;
}

// 分割语法着色的文本节点，给重叠的字符加下划线，不修改源码和字号。
function paintCode(){
    if(!reviewMarks().length||busy)return;
    const walker=document.createTreeWalker($('tokens'),NodeFilter.SHOW_TEXT);
    const nodes=[];
    let begin=0;
    while(walker.nextNode()){
        const node=walker.currentNode;
        nodes.push({node,begin,end:begin+node.length});begin+=node.length;
    }
    for(const {node,begin,end} of nodes){
        const marks=reviewMarks().filter(m=>m.start<end&&m.start+m.length>begin);
        if(!marks.length)continue;
        const fragment=document.createDocumentFragment();
        let left=0;
        for(const m of marks){
            const x=Math.max(0,m.start-begin),y=Math.min(end-begin,m.start+m.length-begin);
            fragment.append(node.data.slice(left,x));
            const red=document.createElement('span');red.className='attention';
            red.textContent=node.data.slice(x,y);fragment.append(red);left=y;
        }
        fragment.append(node.data.slice(left));node.replaceWith(fragment);
    }
}
// 独立创建带颜色的视觉层，只标易读的数学原子。带参数的结构命令仅在 LaTeX 编辑框中提示。
function paintPreview(text,target,marks){
    if(!marks.length||(target===preview&&text!==code.value))return;
    const simple=/^(?:[A-Za-z0-9]|\\(?:alpha|beta|gamma|delta|epsilon|varepsilon|zeta|eta|theta|nu|xi|mu|pi|rho|sigma|tau|phi|varphi|chi|psi|omega|lambda|ell|partial|prime|nabla|infty|Delta|Gamma|Sigma|Omega|Pi|Phi|Psi))$/;
    let marked=text;
    for(const m of [...marks].reverse()){
        if(!simple.test(m.token)||text.slice(m.start,m.start+m.length)!==m.token)continue;
        marked=marked.slice(0,m.start)+'{\\textcolor{#d52f48}{'+m.token+'}}'+marked.slice(m.start+m.length);
    }
    if(marked===text)return;
    try{
        const mirror=document.createElement('div');
        katex.render(marked,mirror,options);
        const colored=mirror.querySelector('.katex-html'),clean=target.querySelector('.katex-html');
        if(colored&&clean&&clean.textContent===colored.textContent)clean.replaceWith(colored);
    }catch(_){/* 视觉层无法单独着色时保留干净公式，编辑框仍定位准确。 */}
}
function locateSpot(mark){
    // 定位到编辑框中的原始字符，同时让长式中的目标行出现在视区内。
    $('reviewDialog').close();code.focus();
    code.setSelectionRange(mark.start,mark.start+mark.length);
    const flagged=[...$('tokens').querySelectorAll('.attention')];
    const index=reviewMarks().findIndex(m=>m===mark);
    if(flagged[index])code.scrollTop=Math.max(0,flagged[index].offsetTop-code.clientHeight/3);
    syncEditor();
}
function readVariant(which){
    const entry=current.review.choices[which];
    if(!entry)return;
    current.active=which;
    current.raw=entry.latex;current.edit=entry.edit;
    $('reviewDialog').close();
    select(current);
}
// 只对独立字母、数字和常用希腊字母提供单字符替换。结构变化仍需手动核对。
function singleReplacement(mark){
    const atom=/^(?:[A-Za-z0-9]|\\(?:alpha|beta|gamma|delta|epsilon|varepsilon|zeta|eta|theta|nu|xi|mu|pi|rho|sigma|tau|phi|varphi|chi|psi|omega|lambda|ell|partial|prime|nabla|infty|Delta|Gamma|Sigma|Omega|Pi|Phi|Psi))$/;
    if(!atom.test(mark.token)||!atom.test(mark.suggestion))return null;
    const left=code.value.slice(0,mark.start),right=code.value.slice(mark.start+mark.length);
    if(code.value.slice(mark.start,mark.start+mark.length)!==mark.token)return null;
    // 防止在相邻控制序列间产生新的 TeX 命令，且先验证替换后的全文仍能排版。
    let sub=mark.suggestion;
    if(/\\[A-Za-z]+$/.test(left)&&/^[A-Za-z]/.test(sub))sub=' '+sub;
    if(sub.startsWith('\\')&&/^[A-Za-z]/.test(right))sub+=' ';
    try{katex.renderToString(left+sub+right,options);}catch(_){return null;}
    return sub;
}
function applyOne(mark){
    const sub=singleReplacement(mark);
    if(!sub)return;
    locateSpot(mark);
    code.setRangeText(sub,mark.start,mark.start+mark.length,'select');
    code.dispatchEvent(new Event('input',{bubbles:true}));
    toast('已修改一处，可用“还原识别结果”撤销当前候选的修改');
}
// 校对窗口的公式只从本机模型或本次编辑产生，源文本不作为 HTML 插入。
function openReview(focusMarks){
    if(!current?.review||busy)return;
    const report=current.review;
    $('compareState').textContent=report.state;
    $('compareAdvice').textContent=report.hint||(report.paired?'请核对变量、角标与符号位置。':'未取得两份完整结果，可手工核对。');
    $('reviewImage').src=current.image;
    $('enhancedBlock').hidden=!current.clarity?.enhanced;
    if(current.clarity?.enhanced)$('reviewEnhanced').src=current.clarity.enhanced;
    $('reviewPicks').replaceChildren();
    for(const [index,option] of report.choices.entries()){
        const card=document.createElement('div'),row=document.createElement('div');
        const label=document.createElement('strong'),action=document.createElement('button');
        card.className='pick'+(index===current.active?' chosen':'');row.className='row';
        label.textContent=option.title+(option.edit!==option.latex?' · 已编辑':'');
        action.className='link';
        action.textContent=index===current.active?'当前结果':'使用此结果';
        action.disabled=index===current.active;
        action.onclick=()=>readVariant(index);
        const math=document.createElement('div');math.className='formula';
        try{katex.render(option.edit,math,options);paintPreview(option.edit,math,option.pending);}
        catch(_){math.textContent=option.edit;math.classList.add('unparsed');}
        row.append(label,action);card.append(row,math);$('reviewPicks').append(card);
    }
    $('markPanel').hidden=!reviewMarks().length;
    $('markList').replaceChildren();
    for(const [i,mark] of reviewMarks().entries()){
        const line=document.createElement('div'),b=document.createElement('button'),name=document.createElement('strong'),tip=document.createElement('span');
        name.textContent=(i+1)+'　'+mark.token;
        tip.textContent=mark.reason+(mark.suggestion?'，备选 '+mark.suggestion:'');
        const link=document.createElement('span');link.textContent='定位';
        b.append(name,tip,link);b.onclick=()=>locateSpot(mark);line.append(b);
        if(singleReplacement(mark)){
            const use=document.createElement('button');use.textContent='替换为 '+mark.suggestion;
            use.className='acceptOne';use.onclick=()=>applyOne(mark);line.append(use);
        }
        $('markList').append(line);
    }
    $('reviewDialog').showModal();
    const width=$('reviewDialog').clientWidth-85;
    for(const el of $('reviewPicks').querySelectorAll('.formula'))sizeMath(el,width,19,1);
    if(focusMarks) $('markPanel').scrollIntoView({block:'start'});
    else $('reviewDialog').scrollTop=0;
}
