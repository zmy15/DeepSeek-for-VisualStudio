var __markdownFailText="{{markdownFailText}}";var __actLabels={retry:"{{retry}}",retryTitle:"{{retryTitle}}",copy:"{{copy}}",copyTitle:"{{copyTitle}}",copied:"{{copied}}"};
window.__sendToHost=function(msg){
    try{window.chrome.webview.postMessage(JSON.stringify(msg));}
    catch(e1){try{window.external.notify(JSON.stringify(msg));}catch(e2){}}
};
window.__openAttachment=function(path){
    if(!path)return;
    window.__sendToHost({type:'openAttachment',path:path});
};
window.__saveSvgImage=function(element){
    try{
        var container=element&&element.closest?element.closest('.svg-diagram-preview'):null;
        var img=container?container.querySelector('img'):null;
        var src=img?(img.getAttribute('src')||''):'';
        var comma=src.indexOf(',');
        if(comma<0)return;
        var binary=atob(src.substring(comma+1));
        var bytes=new Uint8Array(binary.length);
        for(var i=0;i<binary.length;i++)bytes[i]=binary.charCodeAt(i);
        var svg;
        if(typeof TextDecoder!=='undefined'){
            svg=new TextDecoder('utf-8').decode(bytes);
        }else{
            var escaped='';
            for(var j=0;j<bytes.length;j++)escaped+='%'+bytes[j].toString(16).padStart(2,'0');
            svg=decodeURIComponent(escaped);
        }
        window.__sendToHost({type:'saveDiagramAs',svg:svg});
    }catch(e){
        try{console.error('[DeepSeek] saveSvgImage:',e);}catch(e2){}
    }
};
window.__closeSvgPreview=function(){
    var overlay=document.getElementById('svg-preview-overlay');
    if(overlay){
        overlay._svgZoom=1;
        overlay._svgPanX=0;
        overlay._svgPanY=0;
        overlay._svgOverlayPointerDown=false;
        overlay.classList.remove('is-open','is-zoomed','is-dragging');
        window.__applySvgPreviewTransform(overlay);
    }
    document.body.classList.remove('svg-preview-open');
};
window.__applySvgPreviewTransform=function(overlay){
    if(!overlay)return;
    var img=overlay.querySelector('.svg-preview-image-container img');
    var zoom=overlay._svgZoom||1;
    var panX=overlay._svgPanX||0;
    var panY=overlay._svgPanY||0;
    if(img)img.style.transform='translate('+panX+'px,'+panY+'px) scale('+zoom+')';
    var badge=overlay.querySelector('.svg-preview-zoom');
    if(badge)badge.textContent=Math.round(zoom*100)+'%';
};
window.__openSvgPreview=function(img){
    try{
        if(!img)return;
        var overlay=document.getElementById('svg-preview-overlay');
        if(!overlay){
            overlay=document.createElement('div');
            overlay.id='svg-preview-overlay';
            overlay.className='svg-preview-overlay';
            var canvas=document.createElement('div');
            canvas.className='svg-preview-image-container';
            var close=document.createElement('button');
            close.type='button';
            close.className='svg-preview-close';
            close.textContent='×';
            close.addEventListener('click',function(){window.__closeSvgPreview();});
            var zoomLabel=document.createElement('div');
            zoomLabel.className='svg-preview-zoom';
            zoomLabel.textContent='100%';
            overlay.appendChild(canvas);
            overlay.appendChild(close);
            overlay.appendChild(zoomLabel);
            overlay.addEventListener('click',function(e){
                if(e.target===overlay&&overlay._svgOverlayPointerDown)window.__closeSvgPreview();
                overlay._svgOverlayPointerDown=false;
            });
            overlay.addEventListener('wheel',function(e){
                if(!overlay.classList.contains('is-open'))return;
                e.preventDefault();
                var factor=e.deltaY<0?1.15:1/1.15;
                var next=Math.max(1,Math.min(8,(overlay._svgZoom||1)*factor));
                overlay._svgZoom=next;
                if(next<=1){
                    overlay._svgPanX=0;
                    overlay._svgPanY=0;
                }
                overlay.classList.toggle('is-zoomed',next>1);
                window.__applySvgPreviewTransform(overlay);
            },{passive:false});
            overlay.addEventListener('pointerdown',function(e){
                overlay._svgOverlayPointerDown=e.target===overlay;
                if(e.target.tagName!=='IMG'||(overlay._svgZoom||1)<=1)return;
                e.preventDefault();
                overlay._svgDragging=true;
                overlay._svgDragX=e.clientX;
                overlay._svgDragY=e.clientY;
                overlay.classList.add('is-dragging');
                try{overlay.setPointerCapture(e.pointerId);}catch(e2){}
            });
            overlay.addEventListener('pointermove',function(e){
                if(!overlay._svgDragging)return;
                overlay._svgPanX=(overlay._svgPanX||0)+(e.clientX-(overlay._svgDragX||0));
                overlay._svgPanY=(overlay._svgPanY||0)+(e.clientY-(overlay._svgDragY||0));
                overlay._svgDragX=e.clientX;
                overlay._svgDragY=e.clientY;
                window.__applySvgPreviewTransform(overlay);
            });
            var stopSvgDrag=function(e){
                if(!overlay._svgDragging)return;
                overlay._svgDragging=false;
                overlay.classList.remove('is-dragging');
                try{overlay.releasePointerCapture(e.pointerId);}catch(e2){}
            };
            overlay.addEventListener('pointerup',stopSvgDrag);
            overlay.addEventListener('pointercancel',stopSvgDrag);
            document.body.appendChild(overlay);
        }
        var imageContainer=overlay.querySelector('.svg-preview-image-container');
        var closeButton=overlay.querySelector('.svg-preview-close');
        var closeLabel=img.getAttribute('data-preview-close-label')||'Close';
        if(closeButton){
            closeButton.setAttribute('aria-label',closeLabel);
            closeButton.title=closeLabel;
        }
        if(imageContainer){
            imageContainer.textContent='';
            var enlarged=document.createElement('img');
            enlarged.src=img.currentSrc||img.src;
            enlarged.alt=img.alt||'SVG diagram';
            imageContainer.appendChild(enlarged);
        }
        overlay._svgZoom=1;
        overlay._svgPanX=0;
        overlay._svgPanY=0;
        overlay._svgDragging=false;
        overlay._svgOverlayPointerDown=false;
        overlay.classList.remove('is-zoomed','is-dragging');
        window.__applySvgPreviewTransform(overlay);
        overlay.classList.add('is-open');
        document.body.classList.add('svg-preview-open');
    }catch(e){
        try{console.error('[DeepSeek] openSvgPreview:',e);}catch(e2){}
    }
};
window.__wireSvgDiagramPreviews=function(container){
    if(!container)return;
    var previews=container.querySelectorAll('.svg-diagram-preview');
    for(var i=0;i<previews.length;i++){
        var preview=previews[i];
        if(preview.getAttribute('data-svg-wired')==='1')continue;
        var img=preview.querySelector('img.svg-preview-target');
        var button=preview.querySelector('button.svg-save-button');
        if(img){
            img.addEventListener('click',function(){window.__openSvgPreview(this);});
            img.addEventListener('keydown',function(e){
                if(e.key==='Enter'||e.key===' '){
                    e.preventDefault();
                    window.__openSvgPreview(this);
                }
            });
        }
        if(button)button.addEventListener('click',function(){window.__saveSvgImage(this);});
        preview.setAttribute('data-svg-wired','1');
    }
};
document.addEventListener('keydown',function(e){
    if(e.key==='Escape'||e.key==='Esc')window.__closeSvgPreview();
});
window.__retryMessage=function(msgIndex){
    window.__sendToHost({type:'retryMessage',messageIndex:msgIndex});
};
window.__editMessage=function(msgIndex){
    window.__sendToHost({type:'editMessage',messageIndex:msgIndex});
};
window.__editMessageConfirm=function(msgIndex,newText){
    window.__sendToHost({type:'editMessageConfirm',messageIndex:msgIndex,text:newText});
};
window.__loadEarlier=function(){
    window.__sendToHost({type:'loadEarlier'});
};
window.__editMessageCancel=function(msgIndex){
    window.__sendToHost({type:'editMessageCancel',messageIndex:msgIndex});
};
window.__navigateVersion=function(msgIndex,direction){
    window.__sendToHost({type:'navigateVersion',messageIndex:msgIndex,direction:direction});
};
window.__navigateBranch=function(nodeId,direction){
    window.__sendToHost({type:'navigateBranch',nodeId:nodeId,direction:direction});
};
window.__agentApprove=function(requestId){
    window.__sendToHost({type:'agentApprove',requestId:requestId,approved:true});
};
window.__agentDeny=function(requestId){
    window.__sendToHost({type:'agentApprove',requestId:requestId,approved:false});
};
window.__fileDeleteConfirm=function(requestId){
    window.__sendToHost({type:'fileDeleteConfirm',requestId:requestId,confirmed:true});
};
window.__fileDeleteCancel=function(requestId){
    window.__sendToHost({type:'fileDeleteConfirm',requestId:requestId,confirmed:false});
};
window.__terminalApprove=function(requestId){
    window.__sendToHost({type:'terminalApprove',requestId:requestId});
};
window.__terminalSkip=function(requestId){
    window.__sendToHost({type:'terminalSkip',requestId:requestId});
};
window.__answerQuestions=function(requestId){
    // 分页模式下所有题目都在 DOM 中（仅显隐切换），因此提交时按页顺序统一收集答案
    var answers=[];
    var card=document.getElementById('agent-questions');
    if(card){
        var pages=card.querySelectorAll('.aq-page');
        for(var i=0;i<pages.length;i++){
            var page=pages[i];
            var inputs=page.querySelectorAll('input[type=radio]:checked,input[type=checkbox]:checked');
            var selected=[];
            for(var j=0;j<inputs.length;j++) selected.push(inputs[j].value);
            var freeText='';
            var textarea=page.querySelector('textarea');
            if(textarea) freeText=textarea.value.trim();
            var skipped=page.getAttribute('data-skipped')==='true';
            answers.push({selectedOptions:selected,freeText:freeText,skipped:skipped});
        }
    }
    var answersJson=JSON.stringify(answers);
    // 先移除 UI
    var el=document.getElementById('agent-questions');
    if(el) el.remove();
    window.__sendToHost({type:'answerQuestions',requestId:requestId,answers:answersJson});
};
window.__askQuestionsNav=function(requestId,delta){
    var card=document.getElementById('agent-questions');
    if(!card)return;
    var pages=card.querySelectorAll('.aq-page');
    if(!pages.length)return;
    var current=parseInt(card.getAttribute('data-index')||'0',10);
    if(isNaN(current))current=0;
    var target=current+delta;
    if(target<0)target=0;
    if(target>pages.length-1)target=pages.length-1;
    window.__askQuestionsShowPage(card,target);
};
window.__askQuestionsShowPage=function(card,index){
    if(!card)return;
    var pages=card.querySelectorAll('.aq-page');
    if(!pages.length)return;
    if(index<0)index=0;
    if(index>pages.length-1)index=pages.length-1;

    for(var i=0;i<pages.length;i++){
        pages[i].style.display=(i===index)?'block':'none';
    }
    card.setAttribute('data-index',String(index));

    var isLast=(index===pages.length-1);

    // 进度：第 N / M 题
    var progress=document.getElementById('agent-questions-progress');
    if(progress){
        var template=progress.getAttribute('data-template')||'{0} / {1}';
        progress.textContent=template.replace('{0}',String(index+1)).replace('{1}',String(pages.length));
    }

    // 切换箭头：首页隐藏「上一题」，末页隐藏「下一题」（末页改用提交按钮）
    var prev=document.getElementById('agent-questions-prev');
    if(prev)prev.style.visibility=(index===0)?'hidden':'visible';
    var next=document.getElementById('agent-questions-next');
    if(next)next.style.display=isLast?'none':'inline-block';

    // 提交按钮只在最后一题显示
    var submit=document.getElementById('agent-questions-submit');
    if(submit)submit.style.display=isLast?'inline-block':'none';
};
window.__skipCurrentQuestion=function(requestId){
    var card=document.getElementById('agent-questions');
    if(!card)return;
    var pages=card.querySelectorAll('.aq-page');
    if(!pages.length)return;
    var current=parseInt(card.getAttribute('data-index')||'0',10);
    if(isNaN(current))current=0;
    if(current<0)current=0;
    if(current>pages.length-1)current=pages.length-1;

    var page=pages[current];
    page.setAttribute('data-skipped','true');
    var inputs=page.querySelectorAll('input[type=radio],input[type=checkbox]');
    for(var i=0;i<inputs.length;i++)inputs[i].checked=false;
    var textarea=page.querySelector('textarea');
    if(textarea)textarea.value='';

    if(current<pages.length-1){
        window.__askQuestionsShowPage(card,current+1);
        return;
    }
    window.__answerQuestions(requestId);
};
window.__closeQuestions=function(requestId){
    var el=document.getElementById('agent-questions');
    if(el) el.remove();
    window.__sendToHost({type:'answerQuestions',requestId:requestId,answers:'[]'});
};
window.__executeHandoff=function(targetAgent,label){
    window.__sendToHost({type:'executeHandoff',targetAgent:targetAgent,label:label});
};
window.__copyMessage=function(msgIndex){
    var container=document.getElementById('msg-body-'+msgIndex);
    if(!container)return;
    // 优先读取原始 Markdown 内容（`data-raw-content`），避免复制渲染后的 HTML 文本
    var text=container.getAttribute('data-raw-content')||container.innerText||container.textContent||'';
    var ok=false;
    if(navigator.clipboard&&navigator.clipboard.writeText){
        navigator.clipboard.writeText(text).then(function(){window._showCopyFeedback(msgIndex);});
        return;
    }else{
        var ta=document.createElement('textarea');
        ta.value=text;ta.style.cssText='position:fixed;opacity:0';
        document.body.appendChild(ta);ta.select();
        try{document.execCommand('copy');ok=true;}catch(e){}
        document.body.removeChild(ta);
    }
    if(ok)window._showCopyFeedback(msgIndex);
};
window._showCopyFeedback=function(msgIndex){
    var btn=document.getElementById('copy-btn-'+msgIndex);
    if(!btn)return;
    var copyLabel=btn.getAttribute('data-copy-label')||(__actLabels&&__actLabels.copy)||'';
    var copiedLabel=btn.getAttribute('data-copied-label')||(__actLabels&&__actLabels.copied)||'';
    btn.classList.add('copied');
    btn.textContent=copiedLabel;
    btn.style.fontFamily='';
    btn.style.position='';
    setTimeout(function(){
        btn.classList.remove('copied');
        btn.textContent=copyLabel;btn.style.fontFamily='';
        btn.style.position='';
    },1200);
};

// ═══════════════════════════════════════════════
//  流式更新批处理引擎（性能优化核心）
//  C# 通过 PostWebMessageAsString 推送 JSON，
//  JS 通过 requestAnimationFrame 批量应用 DOM 更新，
//  避免每次 ExecuteScriptAsync 阻塞 UI 线程。
// ═══════════════════════════════════════════════
(function(){
    var _streamBuf={};          // 消息索引 → 累积内容
    var _htmlChunks={};         // 大段初始 HTML 的分块投递缓冲区
    var _rafPending=false;      // 是否已有待处理的 rAF
    var _rafTimer=null;         // 兜底定时器（防止 rAF 不触发）

    // ═══ Context Debugger 面板（P2，序号 20 渲染层）═══
    // 懒创建：首条 contextDebug 消息到达时注入固定抽屉（右上角，默认折叠）
    function _applyCtxDebugTheme(panel){
        if(!panel)return;
        var light=document.documentElement.getAttribute('data-theme')==='light';
        var colors=light?{
            bg:'#ffffffee',text:'#333333',border:'#0078d4',
            head:'#005a9e',divider:'#d0d7de',shadow:'rgba(0,0,0,.16)'
        }:{
            bg:'#252526ee',text:'#d4d4d4',border:'#007acc',
            head:'#9cdcfe',divider:'#3f3f46',shadow:'rgba(0,0,0,.4)'
        };
        panel.style.background=colors.bg;
        panel.style.borderColor=colors.border;
        panel.style.color=colors.text;
        panel.style.boxShadow='0 4px 14px '+colors.shadow;
        var head=document.getElementById('ctx-debug-head');
        var body=document.getElementById('ctx-debug-body');
        if(head)head.style.color=colors.head;
        if(body)body.style.borderTopColor=colors.divider;
    }
    window.__applyCtxDebugTheme=function(){
        _applyCtxDebugTheme(document.getElementById('ctx-debug'));
    };
    function _ensureCtxPanel(){
        var p=document.getElementById('ctx-debug');
        if(p){
            _applyCtxDebugTheme(p);
            return p;
        }
        p=document.createElement('div');
        p.id='ctx-debug';
        p.style.cssText='position:fixed;top:8px;right:12px;z-index:9999;'
            +'border:1px solid #007acc;border-radius:8px;font:11px/1.55 Consolas,monospace;'
            +'max-width:420px;display:none;';
        var head=document.createElement('div');
        head.id='ctx-debug-head';
        head.textContent=(window.__ctxDebugLabels||{}).title||'Context';
        head.style.cssText='padding:4px 10px;cursor:pointer;user-select:none;';
        var body=document.createElement('div');
        body.id='ctx-debug-body';
        body.style.cssText='display:none;padding:6px 10px 8px;border-top:1px solid #3f3f46;white-space:pre-wrap;';
        head.addEventListener('click',function(){
            var open=body.style.display!=='none';
            body.style.display=open?'none':'block';
            head.textContent=(window.__ctxDebugLabels||{}).title||'Context';
        });
        p.appendChild(head);p.appendChild(body);
        document.body.appendChild(p);
        _applyCtxDebugTheme(p);
        return p;
    }
    function _renderCtxDebug(d){
        try{
            var panel=_ensureCtxPanel();
            panel.style.display='block';
            _applyCtxDebugTheme(panel);
            var t=window.__ctxDebugLabels||{};
            var rows=[];
            var tk=d.tokens||{};
            rows.push((t.tokens||'Tokens')+' : '+(tk.estimated||0).toLocaleString()+' / '+(tk.budget||0).toLocaleString()
                +'  ('+(tk.percent!=null?tk.percent:0)+'%)');
            var inj=d.injected||{};
            rows.push((t.injected||'Injected')+' : IDE='+!!inj.ide+' ('+(inj.ideChars||0)+' '+(t.characters||'ch')+')'
                +'  IDE='+!!inj.ide);
            var ide=d.ideSnapshot;
            if(ide){
                rows.push((t.file||'File')+' : '+(ide.file||'-'));
                if(ide.hasSelection)rows.push((t.selection||'Selection')+' : L'+ide.selectionStartLine+'-L'+ide.selectionEndLine);
                rows.push((t.cursor||'Cursor')+' : L'+(ide.cursorLine||0)+(ide.symbol?('   '+(t.symbol||'Symbol')+': '+ide.symbol):''));
                rows.push((t.diagnostics||'Diags')+' : '+(ide.errors||0)+' '+(t.errors||'err')+' / '+(ide.warnings||0)+' '+(t.warnings||'warn'));
            }else{
                rows.push('IDE : '+(t.off||'(off)'));
            }
            rows.push((t.turns||'Turns')+' : '+(d.turns||0)
                +'    '+(t.messages||'Messages')+' : '+(d.messages||0)
                +'    '+(t.toolCalls||'Tool Calls')+' : '+(d.toolCalls||0));
            if(d.forwarded){
                rows.push((t.forwarded||'Forwarded')+' : '+(t.messages||'Messages')+' '+(d.forwarded.messages||0)
                    +'    '+(t.toolCalls||'Tool Calls')+' '+(d.forwarded.toolCalls||0)
                    +'    ~'+((d.forwarded.estimatedTokens||0)/1000).toFixed(1)+'k '+(t.tokens||'Tokens'));
            }
            if(d.forwarded){
                var totalMessages=(d.messages||0)+(d.forwarded.messages||0);
                var totalToolCalls=(d.toolCalls||0)+(d.forwarded.toolCalls||0);
                var totalTokens=(tk.estimated||0)+(d.forwarded.estimatedTokens||0);
                rows.push((t.requestEstimate||'Request Estimate')+' : '+(t.messages||'Messages')+' '+totalMessages.toLocaleString()
                    +'    '+(t.toolCalls||'Tool Calls')+' '+totalToolCalls.toLocaleString()
                    +'    ~'+(totalTokens/1000).toFixed(1)+'k '+(t.tokens||'Tokens'));
            }
            if(d.tokensPerSecond){
                var speed=d.tokensPerSecond;
                var speedParts=[];
                if(speed.decode!==null&&speed.decode!==undefined)speedParts.push('decode '+Number(speed.decode).toFixed(1));
                if(speed.endToEnd!==null&&speed.endToEnd!==undefined)speedParts.push('end-to-end '+Number(speed.endToEnd).toFixed(1));
                rows.push((t.tokensPerSecond||'Tokens/s')+' : '+(speed.turn?'turn '+speed.turn+' | ':'')
                    +(speed.outputTokens||0)+' '+(t.tokens||'Tokens')+' | '+speedParts.join(' | '));
            }
            var body=document.getElementById('ctx-debug-body');
            if(body)body.textContent=rows.join('\n');
        }catch(err){ console.error('[DeepSeek] ctxDebug render:',err); }
    }

    // 监听来自 C# 的流式更新消息
    if(window.chrome&&window.chrome.webview){
        window.chrome.webview.addEventListener('message',function(e){
            try{
                var msg=typeof e.data==='string'?JSON.parse(e.data):e.data;
                if(msg.type==='contextDebug'){
                    _renderCtxDebug(msg.d||{});
                    return;
                }
                if(msg.type==='htmlChunk'){
                    var chunkBuf=_htmlChunks[msg.id];
                    if(msg.reset||!chunkBuf){
                        chunkBuf=[];
                        _htmlChunks[msg.id]=chunkBuf;
                    }
                    if(msg.html)chunkBuf.push(msg.html);
                    if(msg.final){
                        delete _htmlChunks[msg.id];
                        window.__appendMessageHtml(chunkBuf.join(''));
                    }
                    return;
                }
                if(msg.type==='stream'){
                    _streamBuf[msg.i]=msg;
                    if(!_rafPending){
                        _rafPending=true;
                        requestAnimationFrame(_flushStreamBuf);
                        // 兜底：250ms 后强制执行（防止 rAF 在某些场景不触发）
                        if(_rafTimer)clearTimeout(_rafTimer);
                        _rafTimer=setTimeout(function(){
                            if(_rafPending)_flushStreamBuf(0);
                        },250);
                    }
                }else if(msg.type==='streamEnd'){
                    // 先取消待处理的 rAF 和定时器，防止 _flushStreamBuf 覆盖已渲染的 Markdown
                    if(_rafTimer){clearTimeout(_rafTimer);_rafTimer=null;}
                    _rafPending=false;
                    delete _streamBuf[msg.i];  // 清除可能残留的流式缓冲，避免 textNode 覆盖 innerHTML

                    // ── 兜底：无论渲染成功与否，先清理流式状态（textNode）──
                    var containerEl = document.getElementById('msg-body-' + msg.i);
                    // 覆盖前先停表并暂存计时起点：innerHTML 会重建 DOM，但定时器对象挂在元素上，
                    // 不清理会让纯正文消息（不含过程块）留下无人回收的 setInterval。
                    var turnStartAt = containerEl ? containerEl._turnStart : null;
                    if (containerEl && containerEl._turnTimer) {
                        clearInterval(containerEl._turnTimer);
                        containerEl._turnTimer = null;
                    }
                    if (containerEl) {
                        containerEl._textNode = null;
                        containerEl.style.whiteSpace = '';
                    }
                    // 渲染 Markdown（独立于 _flushStreamBuf，不受其异常影响）
                    if (msg.html) {
                        try {
                            var container = containerEl;
                            if (container) {
                                container.innerHTML = msg.html;
                                // 落定过程折叠块摘要：覆盖前已停表，这里把计时起点写回，
                                // 由 _finishTurnTimer 重新查询新的 summary 并写「已完成，用时 xxx」。
                                // 纯正文消息不含 .turn-process，函数内部查不到节点会安全返回。
                                if (turnStartAt != null) {
                                    container._turnStart = turnStartAt;
                                    _finishTurnTimer(container);
                                }
                                // 存储原始 Markdown 内容，供复制按钮使用
                                if (msg.rawContent) {
                                    container.setAttribute('data-raw-content', msg.rawContent);
                                }
                                // 注入尾部 HTML：容器必须与 C# 侧 BuildFooterContainerHtml 一致
                                // （class=msg-footer，且落在 #msg-body-N 内部），否则页面重建后
                                // 缓存条会从内容卡片里掉出来变成独立卡片。
                                if(msg.footerHtml){
                                    var footerDiv=document.createElement('div');
                                    footerDiv.className='msg-footer';
                                    footerDiv.innerHTML=msg.footerHtml;
                                    container.appendChild(footerDiv);
                                }
                                // 思考内容已并入时间线，随 msg.html 一并渲染，不再单独覆盖
                                // 高亮代码块
                                var msgDiv=document.getElementById('msg-'+msg.i);
                                if(msgDiv&&window.hljs)decorateCodeBlocks(msgDiv);
                                // 渲染数学公式（KaTeX）
                                window.__renderMath(container);
                                // 渲染 Mermaid 图表
                                window.__renderMermaid(container);
                                window.__wireSvgDiagramPreviews(container);
                            }
                        } catch(renderErr) {
                            // ── innerHTML 渲染失败时的降级：显示带样式的错误提示 ──
                            console.error('[DeepSeek] streamEnd render error:', renderErr);
                            if (containerEl) {
                                containerEl.innerHTML = '<div style=\'padding:12px;border-left:3px solid #e07878;background:#2a1a1a;color:#e07878;font-size:12px\'>' + (window.__markdownFailText||'') + '</div>' +
                                    '<pre style=\'max-height:300px;overflow-y:auto;font-size:11px;margin-top:8px\'>' +
                                    (msg.rawContent||'').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;') +
                                    '</pre>';
                            }
                        }
                    }
                    // 注入重试/复制按钮（无论渲染成功与否都尝试注入，失败时也能看到按钮）
                    try {
                        var msgDiv2=document.getElementById('msg-'+msg.i);
                        if(msgDiv2&&!document.getElementById('retry-btn-'+msg.i)){
                            var retryBtn=document.createElement('button');
                            retryBtn.id='retry-btn-'+msg.i;
                            retryBtn.className='msg-action-btn retry-btn';
                            retryBtn.textContent=msg.retryLabel||__actLabels.retry;
                            retryBtn.title=msg.retryTitle||__actLabels.retryTitle;
                            retryBtn.onclick=function(){window.__retryMessage(msg.i);};
                            var row=document.querySelector('#msg-'+msg.i+' .msg-actions-row');
                            if(!row){row=document.createElement('div');row.className='msg-actions-row';
                                var bubble=msgDiv2.querySelector('.msg-bubble')||msgDiv2;
                                bubble.appendChild(row);}
                            row.insertBefore(retryBtn,row.firstChild);
                        }
                        if(msgDiv2&&!document.getElementById('copy-btn-'+msg.i)){
                            var copyBtn=document.createElement('button');
                            copyBtn.id='copy-btn-'+msg.i;
                            copyBtn.className='msg-action-btn copy-msg-btn';
                            copyBtn.textContent=msg.copyBtn||__actLabels.copy;
                            copyBtn.title=msg.copyLabel||__actLabels.copyTitle;
                            copyBtn.setAttribute('data-copy-label',msg.copyBtn||__actLabels.copy);
                            copyBtn.setAttribute('data-copied-label',msg.copyFeedback||__actLabels.copied);
                            copyBtn.onclick=function(){window.__copyMessage(msg.i);};
                            var row2=document.querySelector('#msg-'+msg.i+' .msg-actions-row');
                            if(row2)row2.appendChild(copyBtn);
                            else{var mb=document.getElementById('msg-body-'+msg.i);
                                if(mb)mb.parentNode.insertBefore(copyBtn,mb.nextSibling);}
                        }
                    } catch(btnErr) {
                        console.error('[DeepSeek] streamEnd button injection error:', btnErr);
                    }
                    // 清除状态栏文本
                    var st = document.getElementById('status-text');
                    if (st) st.textContent = '';
                }else if(msg.type==='prependHtml'){
                    // 先移除旧的「加载更早」入口：前插的 html 自带新按钮（“还有 N 条”已更新），
                    // 旧按钮不移除会残留在消息中间，多次加载后出现多个入口。
                    var oldWraps=document.querySelectorAll('#load-earlier-wrap');
                    for(var ow=0;ow<oldWraps.length;ow++){
                        var owp=oldWraps[ow].parentNode;
                        if(owp)owp.removeChild(oldWraps[ow]);
                    }
                    var cc2=document.getElementById('chat-container');
                    if(cc2){
                        cc2.insertAdjacentHTML('afterbegin',msg.html);
                        if(typeof window.__wireSvgDiagramPreviews==='function'){
                            window.__wireSvgDiagramPreviews(cc2);
                        }
                    }
                    var lb=document.getElementById('load-earlier-wrap');
                    if(lb&&!msg.hasMore){lb.parentNode.removeChild(lb);}
                }else if(msg.type==='appendHtml'){
                    // ── 增量追加 HTML（避免 NavigateToString 全量刷新导致滚动/闪烁）──
                    var temp=document.createElement('div');
                    temp.innerHTML=msg.html;
                    var fragment=document.createDocumentFragment();
                    while(temp.firstChild)fragment.appendChild(temp.firstChild);
                    var chatContainer=document.getElementById('chat-container');
                    if(chatContainer){
                        var taskPanel=chatContainer.querySelector('[id^="agent-task-panel-"]');
                        if(taskPanel)chatContainer.insertBefore(fragment,taskPanel);
                        else chatContainer.appendChild(fragment);
                        if(typeof window.__scrollToBottom==='function')window.__scrollToBottom('auto');
                    }
                }
            }catch(e) {
                console.error('[DeepSeek] Message handler error:', e);
            }
        });
    }

    // ── 思考片段标记（与 C# ChatHtmlService.ThinkSegmentOpen/Close 保持一致）──
    var THINK_OPEN='\u27E6think\u27E7';
    var THINK_CLOSE='\u27E6/think\u27E7';

    // 剥离文本中的思考片段标记段，只留下正文。
    function _stripThinkSegments(text){
        if(!text||text.indexOf(THINK_OPEN)<0)return text||'';
        var out=text;
        for(;;){
            var s=out.indexOf(THINK_OPEN);
            if(s<0)break;
            var e=out.indexOf(THINK_CLOSE,s+THINK_OPEN.length);
            if(e<0){out=out.substring(0,s);break;}
            out=out.substring(0,s)+out.substring(e+THINK_CLOSE.length);
        }
        return out;
    }

    // 取文本最后一个非空行。
    function _lastNonEmptyLine(text){
        if(!text)return '';
        var lines=String(text).split('\n');
        for(var i=lines.length-1;i>=0;i--){var l=lines[i].trim();if(l)return l;}
        return '';
    }

    // 取文本第一个非空行：折叠摘要用首行概括「这段在想什么」。
    function _firstNonEmptyLine(text){
        if(!text)return '';
        var lines=String(text).split('\n');
        for(var i=0;i<lines.length;i++){var l=lines[i].trim();if(l)return l;}
        return '';
    }

    // 取时间线里最后一个思考片段的正文（片段可能尚未闭合，此时取到文本末尾）。
    function _lastThinkText(text){
        if(!text)return '';
        var open=text.lastIndexOf(THINK_OPEN);
        if(open<0)return '';
        var body=String(text).substring(open+THINK_OPEN.length);
        var end=body.indexOf(THINK_CLOSE);
        return end<0?body:body.substring(0,end);
    }

    // 折叠块摘要行：显示「最新发生的活动」一行。
    // 思考增量与工具行谁后到就显示谁——只从过程时间线取最后一行的旧实现
    // 在纯思考阶段恒为空，折叠块收起时看不到任何滚动内容，只能等工具行出现。
    function _updateProcessSummary(container){
        if(!container)return;
        var latestEl=container.querySelector(':scope > .turn-process > summary .turn-process-latest');
        if(!latestEl)return;

        var raw=container._rawStream||'';
        var thinkLine=_lastNonEmptyLine(container._thinkLive||'')
            ||_lastNonEmptyLine(_lastThinkText(raw));
        var processLine=_lastNonEmptyLine(_stripThinkSegments(raw));
        var line=container._summarySource==='think'&&thinkLine?thinkLine:processLine;
        if(!line)line=thinkLine;
        if(latestEl.textContent!==line)latestEl.textContent=line;
    }

    // 更新（必要时创建）本轮「正在思考」的尾部折叠行：摘要行随 chunk 滚动显示最新一行，
    // 全文写进折叠体。折叠由 details 原生维护，展开与否完全由用户点击决定。
    // 思考一旦被并入时间线（c 里出现闭合片段），这一行会由 _renderProcessTimeline
    // 就地替换成正式思考行（不再带 think-live，摘要随之改为首行），避免出现两份。
    window.__updateThink=function(bodyEl,text){
        try{
            if(!bodyEl||!text)return;
            var el=bodyEl.querySelector(':scope > .think-line.think-live');
            if(!el)_createThinkLine(bodyEl,text,true);
            else _applyThinkContent(el,text);
        }catch(e){}
    };

    // 确保消息气泡内的过程折叠外壳存在，返回可插入内容的 .turn-process-body。
    // 外壳由前端懒创建：流式首帧时气泡里还没有任何过程结构；历史消息则自带 details。
    function _ensureTurnProcess(container){
        if(!container)return null;
        var body=container.querySelector(':scope > .turn-process > .turn-process-body');
        if(body)return body;
        var details=document.createElement('details');
        details.className='turn-process';
        var summary=document.createElement('summary');
        var state=document.createElement('span');
        state.className='turn-process-state';
        var latest=document.createElement('span');
        latest.className='turn-process-latest';
        summary.appendChild(state);
        summary.appendChild(latest);
        details.appendChild(summary);
        var bodyEl=document.createElement('div');
        bodyEl.className='turn-process-body';
        details.appendChild(bodyEl);
        // 插到气泡首位：过程内容先于最终答复出现，与静态渲染的顺序保持一致
        container.insertBefore(details,container.firstChild);
        _startTurnTimer(container);
        return bodyEl;
    }

    // 确保气泡内存在承载最终答复的容器，返回该元素。
    // 答复必须落在过程折叠块之外：过程内容可折叠，但答复是结论，不应被折起来。
    function _ensureFinalBody(container){
        if(!container)return null;
        var existing=container.querySelector(':scope > .turn-final-body');
        if(existing)return existing;
        var div=document.createElement('div');
        div.className='turn-final-body';
        div.style.whiteSpace='pre-line';  // 流式内容保留换行
        // 插到过程折叠块之后：保持「先过程、后结论」的阅读顺序
        var details=container.querySelector(':scope > .turn-process');
        if(details&&details.nextSibling)container.insertBefore(div,details.nextSibling);
        else container.appendChild(div);
        return div;
    }

    // ── 过程区时间线渲染 ──
    // c 承载「时间线 + 正文」，其中思考片段用 ⟦think⟧…⟦/think⟧ 包裹。
    // 静态渲染（C# RenderTimelineHtml）本来就把思考片段就地渲染成 .think-line；
    // 流式路径此前用 _stripThinkSegments 整段切掉，标记位只剩换行，于是过程区
    // 中间出现与思考片段等量的空行、思考内容整段消失。这里改为同等结构就地落位：
    // 过程行落 .turn-process-text，思考段落 .think-line，顺序与静态渲染一致。

    // 追加一段过程行；紧跟在思考行后面的换行没有意义（行间已有 gap），顺手去掉。
    function _appendProcessText(bodyEl,text){
        if(!bodyEl||!text)return;
        var last=bodyEl.lastElementChild;
        var afterThink=!!(last&&last.classList&&last.classList.contains('think-line'));
        if(afterThink)text=text.replace(/^\r?\n+/,'');
        if(!text)return;
        if(!afterThink&&last&&last.classList&&last.classList.contains('turn-process-text')){
            last.textContent+=text;
            return;
        }
        var div=document.createElement('div');
        div.className='turn-process-text';
        div.style.whiteSpace='pre-line';  // 流式内容保留换行
        div.textContent=text;
        bodyEl.appendChild(div);
    }

    // 思考行之前的尾部换行会多渲染一行空白，落位前先清掉。
    function _trimTextBeforeThink(bodyEl){
        var last=bodyEl.lastElementChild;
        if(!last||!last.classList||!last.classList.contains('turn-process-text'))return;
        var trimmed=last.textContent.replace(/[\r\n]+$/,'');
        if(trimmed===last.textContent)return;
        if(trimmed)last.textContent=trimmed;
        else last.remove();
    }

    // 写入思考正文：全文进折叠体，摘要行按片段状态取值（CSS 单行省略）——
    // 进行中（.think-live）滚动显示最新一行，让用户看到当前在想什么；
    // 片段闭合后显示第一行，用开头一句概括这段思考。
    function _applyThinkContent(el,text){
        if(!el)return;
        var full=el.querySelector('.think-full');
        if(full&&full.textContent!==text)full.textContent=text;
        var latest=el.querySelector('.think-latest');
        if(latest){
            var live=!!(el.classList&&el.classList.contains('think-live'));
            var line=live?_lastNonEmptyLine(text):_firstNonEmptyLine(text);
            if(latest.textContent!==line)latest.textContent=line;
        }
    }

    // 创建一个思考折叠行。isLive 标记「尚未并入时间线」的尾部行。
    function _createThinkLine(bodyEl,text,isLive){
        _trimTextBeforeThink(bodyEl);
        var el=document.createElement('details');
        el.className='think-line'+(isLive?' think-live':'');
        var summary=document.createElement('summary');
        var latest=document.createElement('span');
        latest.className='think-latest';
        summary.appendChild(latest);
        el.appendChild(summary);
        var full=document.createElement('div');
        full.className='think-full';
        el.appendChild(full);
        bodyEl.appendChild(el);
        _applyThinkContent(el,text);
        return el;
    }

    // 思考片段闭合后，临时行必须让位给就地渲染的正式行。
    function _removeLiveThink(bodyEl){
        var live=bodyEl.querySelector(':scope > .think-line.think-live');
        if(live)live.remove();
    }

    // 解析 timeline 的尾部增量，返回已消费的字符数。
    // 未闭合的思考片段整段留给下一帧，避免半截内容被重复追加。
    function _appendProcessTail(container,bodyEl,tail){
        var pos=0;
        while(pos<tail.length){
            var open=tail.indexOf(THINK_OPEN,pos);
            if(open<0){
                _appendProcessText(bodyEl,tail.substring(pos));
                pos=tail.length;
                break;
            }
            _appendProcessText(bodyEl,tail.substring(pos,open));
            var bodyStart=open+THINK_OPEN.length;
            var close=tail.indexOf(THINK_CLOSE,bodyStart);
            if(close<0)return open;
            _removeLiveThink(bodyEl);
            _createThinkLine(bodyEl,tail.substring(bodyStart,close),false);
            container._thinkLive='';
            pos=close+THINK_CLOSE.length;
        }
        return pos;
    }

    // 增量渲染过程区：c 在工具轮内只追加，按「已消费前缀」续写；
    // 前缀不匹配（整段替换、正文被并入时间线）时退回整块重建。
    function _renderProcessTimeline(container,raw){
        if(!container)return;
        raw=String(raw);
        // 纯问答轮次没有过程时间线：不要为一条空 c 凭空造出空的折叠块。
        if(raw.length===0&&!container.querySelector(':scope > .turn-process'))return;
        var bodyEl=_ensureTurnProcess(container);
        if(!bodyEl)return;

        var consumed=container._procConsumed||'';
        if(consumed.length>raw.length||raw.substring(0,consumed.length)!==consumed){
            _rebuildProcessTimeline(container,bodyEl,raw);
            return;
        }
        if(raw.length===consumed.length)return;
        var tail=raw.substring(consumed.length);
        var used=_appendProcessTail(container,bodyEl,tail);
        container._procConsumed=consumed+tail.substring(0,used);
    }

    // 整块重建过程区（整段替换 / 首次渲染）。折叠态按「第几个思考行」迁移，
    // 避免工具边界重建把用户展开的思考行全部收起。
    function _rebuildProcessTimeline(container,bodyEl,raw){
        var openFlags=[];
        var oldRows=bodyEl.querySelectorAll(':scope > .think-line');
        for(var i=0;i<oldRows.length;i++)openFlags.push(!!oldRows[i].open);

        while(bodyEl.firstChild)bodyEl.removeChild(bodyEl.firstChild);

        var pos=0,thinkIndex=0,hasThink=false,liveStart=-1;
        while(pos<raw.length){
            var open=raw.indexOf(THINK_OPEN,pos);
            if(open<0){
                _appendProcessText(bodyEl,raw.substring(pos));
                break;
            }
            _appendProcessText(bodyEl,raw.substring(pos,open));
            var bodyStart=open+THINK_OPEN.length;
            var close=raw.indexOf(THINK_CLOSE,bodyStart);
            if(close<0){
                _createThinkLine(bodyEl,raw.substring(bodyStart),true);
                hasThink=true;
                liveStart=open;
                break;
            }
            var row=_createThinkLine(bodyEl,raw.substring(bodyStart,close),false);
            if(openFlags[thinkIndex])row.open=true;
            thinkIndex++;
            hasThink=true;
            pos=close+THINK_CLOSE.length;
        }

        // 未闭合的思考片段不进入已消费前缀：等它闭合后再由增量路径合成正式行
        container._procConsumed=liveStart>=0?raw.substring(0,liveStart):raw;
        if(hasThink&&liveStart<0)container._thinkLive='';
    }

    // 启动过程折叠块的计时：摘要行每秒刷新一次耗时。
    // 计时起点取前端首次收到该消息流式帧的时刻，前后端不共享时间基准，避免时钟漂移。
    function _startTurnTimer(container){
        if(!container||container._turnTimer)return;
        if(container._turnStart==null)container._turnStart=performance.now();
        container._turnTimer=setInterval(function(){
            var state=container.querySelector(':scope > .turn-process > summary .turn-process-state');
            if(!state||!window.__turnProcessLabels)return;
            var secs=Math.max(0,Math.round((performance.now()-container._turnStart)/1000));
            state.textContent=String(window.__turnProcessLabels.running).replace('{0}',secs+'s');
        },1000);
    }

    // 停止计时并落定「已完成，用时 xxx」；无计时数据（如重载后收到迟到终态）时去掉占位符。
    function _finishTurnTimer(container){
        if(!container)return;
        if(container._turnTimer){clearInterval(container._turnTimer);container._turnTimer=null;}
        var state=container.querySelector(':scope > .turn-process > summary .turn-process-state');
        if(!state||!window.__turnProcessLabels)return;
        var template=String(window.__turnProcessLabels.completed);
        state.textContent=container._turnStart!=null
            ? template.replace('{0}',Math.max(0,Math.round((performance.now()-container._turnStart)/1000))+'s')
            : template.replace(/\s*·?\s*\{0\}/,'');
    }

    function _flushStreamBuf(ts){
        var keys=Object.keys(_streamBuf);
        if(keys.length===0){_rafPending=false;return;}

        // 批量处理所有待更新的消息
        for(var i=0;i<keys.length;i++){
            var msg=_streamBuf[keys[i]];
            if(!msg)continue;

            var container=document.getElementById('msg-body-'+msg.i);

            // 累积未经剥离的原始流文本：思考片段就藏在这里，正文剥离后无法反推。
            if(container&&(msg.c!==undefined||msg.cd!==undefined)){
                if(msg.c!==undefined)container._rawStream=msg.c;
                else container._rawStream=(container._rawStream||'')+msg.cd;
            }

            // 更新正文内容：答复文本节点挂在 .turn-final-body（折叠块之外）内
            if(container&&(msg.c!==undefined||msg.cd!==undefined||msg.fc!==undefined)){
                // 防护：若 streamEnd 已将 _textNode 显式置为 null，说明已渲染完成，
                //    此时不应再创建 textNode 覆盖 innerHTML（防止 late chunk 竞态）
                if(container._textNode===null)continue;
                var textNode=container._textNode;
                if(!textNode){
                    var finalBody=_ensureFinalBody(container);
                    if(!finalBody)continue;
                    textNode=document.createTextNode('');
                    container._textNode=textNode;
                    // 正文挂在折叠块之外：折叠块只装过程内容，答复直接显示在气泡里。
                    finalBody.appendChild(textNode);
                }
                // 过程区落在折叠块内部：c 只承载过程时间线（工具调用 / 思考片段 / 中间步骤）。
                // 思考片段不再整段剥离（那样标记位只剩空行，思考内容整段看不到），
                // 而是按原文顺序就地渲染成 .think-line，与静态渲染结构一致。
                if(msg.c!==undefined){
                    _renderProcessTimeline(container,msg.c);
                }

                if(msg.fc!==undefined){
                    // 最终答复：只落到折叠块之外。答复与过程分通道下发，
                    // c 里不会再混入正文，因此这里也不需要剥离任何过程行。
                    if(textNode.data!==msg.fc){
                        // 纯追加时走 appendData：避免每帧整块改写文本、触发整段重排版
                        if(textNode.data&&msg.fc.indexOf(textNode.data)===0){
                            textNode.appendData(msg.fc.substring(textNode.data.length));
                        }else{
                            textNode.textContent=msg.fc;
                        }
                    }
                }else if(msg.cd!==undefined)textNode.appendData(msg.cd);
            }

            // 思考增量：rd 是纯增量帧，r 是全量快照。累积成尾部「正在思考」行，
            // 摘要行随每个 chunk 滚动一行；思考被并入时间线后由 _renderProcessTimeline
            // 收编成正式行（位置也随之落到真实发生处）。
            if(container){
                if(msg.r!==undefined)container._thinkLive=msg.r;
                else if(msg.rd!==undefined)container._thinkLive=(container._thinkLive||'')+msg.rd;
                // c 里已经带思考片段时，时间线会就地渲染它们；再叠加尾部行会显示两份。
                if(msg.c!==undefined&&msg.c.indexOf(THINK_OPEN)>=0){
                    container._thinkLive='';
                }else{
                    var thinkText=container._thinkLive||'';
                    if(thinkText)window.__updateThink(_ensureTurnProcess(container),thinkText);
                }
            }

            // 摘要行滚动显示折叠内「最新发生的活动」：思考与工具行按到达顺序抢占。
            // 只从 _rawStream（过程时间线）取最后一行的旧实现，在纯思考阶段永远是空，
            // 于是折叠块收起时看不到任何滚动内容，只能等工具行出现。
            if(container){
                if(msg.r!==undefined||msg.rd!==undefined)container._summarySource='think';
                if(msg.c!==undefined)container._summarySource='process';
                _updateProcessSummary(container);
            }
        }

        _streamBuf={};
        _rafPending=false;
        if(_rafTimer){clearTimeout(_rafTimer);_rafTimer=null;}
        // 流式期间用 auto：高频刷新下反复发起 smooth 滚动会互相打断，
        // 在合成器里堆积动画，是长会话流式卡顿的常见来源。
        if (typeof window.__scrollToBottom === 'function') {
            window.__scrollToBottom('auto');
        }
    }

    // ── 滚到顶部自动加载更早的消息 ──
    // 按钮 #load-earlier-btn 只在还有更早消息时由 C# 侧渲染（BuildMessagesWindowHtml）；
    // 每次「上滚到顶」只自动拉一批：滚离顶部（>120px）才重新武装，避免前插后仍停在
    // 顶端时反复请求、一口气拉回整段历史。想继续加载可再滚一次或点按钮。
    var __loadEarlierArmed=false;
    var __loadEarlierTick=false;
    function __autoLoadEarlierCheck(){
        __loadEarlierTick=false;
        var y=window.scrollY||document.documentElement.scrollTop||document.body.scrollTop||0;
        if(y>120){__loadEarlierArmed=true;return;}
        if(y>40||!__loadEarlierArmed)return;
        if(!document.getElementById('load-earlier-btn'))return;
        __loadEarlierArmed=false;
        if(typeof window.__loadEarlier==='function')window.__loadEarlier();
    }
    window.addEventListener('scroll',function(){
        if(__loadEarlierTick)return;
        __loadEarlierTick=true;
        if(window.requestAnimationFrame)window.requestAnimationFrame(__autoLoadEarlierCheck);
        else setTimeout(__autoLoadEarlierCheck,50);
    },{passive:true});
})();