const {invoke} = window.__TAURI__.core;
const tabs = [
  {key:"runtime",label:"Runtime",icon:"◉",role:"feature-readiness",actions:["refresh","ensure","probe"]},
  {key:"recognition",label:"Recognition",icon:"▣",role:"emulated-ocr",actions:["recognize"]},
  {key:"models",label:"Models",icon:"⬡",role:"model-inventory",actions:["refresh"]},
  {key:"traces",label:"Traces",icon:"▤",role:"execution-trace",actions:["refresh"]},
  {key:"settings",label:"Settings",icon:"⚙",role:"local-runtime-configuration",actions:["configure"]}
];
const state = {tab:"runtime",state:null,models:[],traces:[],output:null,flipped:false};
const $=id=>document.getElementById(id);
const json=value=>JSON.stringify(value,null,2);
const node=(tag,className="",text="")=>{const value=document.createElement(tag);if(className)value.className=className;if(text)value.textContent=text;return value};
const setStatus=(text,error=false)=>{$("status").textContent=text;$("status").dataset.error=String(error)};
async function call(name,args){try{return await invoke(name,args)}catch(error){setStatus(String(error),true);throw error}}
function button(label,action,primary=false){const value=node("button",`button${primary?" primary":""}`,label);value.dataset.action=action;return value}
function facts(values){const list=node("dl","facts");for(const [key,value] of values){const item=node("div");item.append(node("dt","",key),node("dd","",String(value)));list.append(item)}return list}
function empty(title,detail,action){const stage=node("div","stage");const content=node("div","empty-stage");content.append(node("span","play-glyph","◈"),node("h3","",title),node("p","",detail));if(action)content.append(action);stage.append(content);return stage}
async function refresh(){
  state.state=await call("get_text_recognizer_state");
  [state.models,state.traces]=await Promise.all([call("list_models"),call("list_traces")]);
  $("rail-state").textContent=state.state.state;
  setStatus(`${state.state.state} · ${state.models.length} model profile(s) · ${state.traces.length} trace(s)`);
  render();
}
function contract(){
  const card={
    schema:"https://darbotlabs.github.io/yumlog/npu-emulator-card.schema.json",version:"1.0",
    id:"yumlog.npu.text-recognizer",title:"NPU TextRecognizer",role:"adaptive-runtime",
    containerType:"npu-emulator-card",
    description:"CPU-native NPU lifecycle emulation; this build has no executable OCR worker.",
    state:state.state??{state:"Unknown",detail:"Runtime not initialized."},
    models:state.models,traces:state.traces,
    flipcard:{size:$("npu-card").dataset.size,sizes:["compact","studio","wide"],front:{title:"Runtime",defaultTab:"runtime"},back:{title:"Contract",schema:"https://darbotlabs.github.io/yumlog/npu-emulator-card.schema.json"},tabs}
  };
  return card;
}
function renderFace(){
  const face=$("tool-face");face.replaceChildren();
  if(state.tab==="runtime"){
    face.append(empty(state.state?.state??"NPU runtime",state.state?.detail??"Starting local runtime probe.",button("Refresh runtime","refresh")),facts([
      ["Execution target","npu-emulated-cpu (declaration only)"],["Capability","TextRecognizer"],["Model profiles",state.models.length],["Trace entries",state.traces.length]
    ]));
  }else if(state.tab==="recognition"){
    const result=state.output && Object.hasOwn(state.output,"isAvailable") ? state.output : null;
    face.append(empty("Recognition viewport",result?result.message:"Choose an image path to inspect the unavailable-worker response; no OCR is executed by this app.",button("Probe recognition contract","recognize",true)));
    if(result)face.append(node("pre","code",json(result)));
  }else if(state.tab==="models"){
    face.append(node("div","surface-toolbar"));const list=node("div","item-list");for(const model of state.models){const row=node("div","output-row");row.append(node("strong","",model.name??model.id??"Model"),node("small","",model.state??model.provider??json(model)));list.append(row)}face.append(list);
  }else if(state.tab==="traces"){
    face.append(node("div","surface-toolbar"));const list=node("div","item-list");for(const trace of state.traces.slice().reverse()){const row=node("div","output-row");row.append(node("strong","",trace.kind??trace.operation??"Trace"),node("small","",trace.timestamp??json(trace)));list.append(row)}face.append(state.traces.length?list:empty("Trace journal","No runtime events have been recorded yet."));
  }else face.append(empty("NPU Studio settings","The emulator uses the local Yumlog runtime contract and short Cargo build target."));
}
function renderPane(){
  const pane=$("tools");pane.replaceChildren();
  if(state.tab==="runtime"){pane.append(node("h3","section-title","Runtime controls"),node("p","hint","Inspect readiness or record an explicit worker-availability probe. This build never pulls an image or provisions a model."));const stack=node("div","stack");stack.append(button("Refresh state","refresh"),button("Check emulated worker","ensure",true),button("Probe container runtime","probe"));pane.append(stack);pane.append(node("h3","section-title","Current state"));pane.append(node("pre","code",json(state.state)));}
  else if(state.tab==="recognition"){pane.append(node("h3","","Recognition probe"),node("p","hint","Submit an absolute local image path to inspect the contract. The current response is explicitly unavailable because no OCR worker is implemented."));const field=node("label","field","Image path");const input=node("input");input.id="image-path";input.type="text";input.placeholder="C:\\Yumlog\\frame.png";field.append(input);pane.append(field,button("Probe OCR contract","recognize",true));}
  else if(state.tab==="models"){pane.append(node("h3","","Models"),node("p","hint","Registered CPU target declarations; no worker is executable in this build."),node("pre","code",json(state.models)));}
  else if(state.tab==="traces"){pane.append(node("h3","","Trace journal"),node("p","hint","Readiness, worker-probe, and recognition-rejection events."),node("pre","code",json(state.traces)));}
  else pane.append(node("h3","","Local configuration"),node("p","hint","Runtime state is local-only. No model or image data leaves this machine."));
}
function renderTabs(){const nav=$("tabs");nav.replaceChildren(...tabs.map(tab=>{const item=button(tab.label,`tab:${tab.key}`);item.className="tab";item.setAttribute("role","tab");item.id=`tab-${tab.key}`;item.setAttribute("aria-selected",String(state.tab===tab.key));item.append(node("i","tab-icon",tab.icon));return item}));}
function renderContract(){const face=$("contract-face");face.replaceChildren(node("h3","","Yumlog NPU AgentCard"),node("p","hint","Schema-bound viewport contract for the native NPU emulator runtime."),node("pre","code",json(contract())));}
function render(){renderFace();renderPane();renderTabs();renderContract();$("card-title").textContent=tabs.find(item=>item.key===state.tab).label;$("npu-card").dataset.flipped=String(state.flipped);$("flip").setAttribute("aria-expanded",String(state.flipped));$("flip").textContent=state.flipped?"⇄  Tool view":"⇄  Contract";$("tool-face").inert=state.flipped;$("contract-face").inert=!state.flipped}
document.addEventListener("click",async event=>{
  const target=event.target.closest("[data-action]");if(!target)return;const action=target.dataset.action;
  try{
    if(action.startsWith("tab:")){state.tab=action.slice(4);render();return}
    if(action==="refresh")await refresh();
    else if(action==="ensure"){state.output=await call("ensure_text_recognizer_ready");await refresh()}
    else if(action==="probe"){state.output=await call("probe_container_runtime");setStatus("Container runtime probe completed.");render()}
    else if(action==="recognize"){const path=$("image-path")?.value.trim();if(!path){setStatus("Enter an image path.",true);return}state.output=await call("recognize_text",{request:{imagePath:path,mode:"npu-emulated-cpu",trace:true}});await refresh()}
  }catch{}
});
$("flip").addEventListener("click",()=>{state.flipped=!state.flipped;render()});
$("card-size").addEventListener("change",event=>{$("npu-card").dataset.size=event.target.value;renderContract()});
$("library-toggle").addEventListener("click",()=>{const open=document.body.dataset.libraryOpen!=="true";document.body.dataset.libraryOpen=String(open);$("library-toggle").setAttribute("aria-expanded",String(open))});
$("probe-header").addEventListener("click",async()=>{state.output=await call("probe_container_runtime");setStatus("Container runtime probe completed.");render()});
$("provision-header").addEventListener("click",async()=>{state.output=await call("ensure_text_recognizer_ready");await refresh()});
$("open-traces").addEventListener("click",()=>{state.tab="traces";render()});
refresh().catch(error=>{setStatus(String(error),true);render()});
