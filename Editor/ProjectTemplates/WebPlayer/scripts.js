// Interpreter for the closed set of IL instructions and engine calls validated by WebScriptCompiler.
// Script names and values are data, never passed to eval or the DOM as markup.
BladePlayback.scripts = world => {
  "use strict";
  const {data:{code},nodes,hooks,pose,setPose,add,scale,unit,mul,rotate,dot,cross,axis,euler}=world;
  const keys=new Set(), down=new Set(), up=new Set(), buttons=new Set();
  let mouse=[0,0];
  const keyId=e=>e.keyCode || (/^Key[A-Z]$/.test(e.code) ? e.code.charCodeAt(3) :
    ({ShiftLeft:16,ControlLeft:17,Space:32,ArrowLeft:37,ArrowUp:38,ArrowRight:39,ArrowDown:40})[e.code]);
  addEventListener("keydown",e=>{
    if(e.target.tagName==="SELECT") return;
    const id=keyId(e);
    if(!keys.has(id)) down.add(id);
    keys.add(id);
  });
  addEventListener("keyup",e=>{keys.delete(keyId(e));up.add(keyId(e));});
  addEventListener("blur",()=>{keys.clear();down.clear();buttons.clear();up.clear();mouse=[0,0];});
  const mouseId=e=>[0,2,1,3,4][e.button];
  const cameraTouch=e=>e.pointerType==="touch" && world.scriptCamera && e.target.tagName==="CANVAS";
  addEventListener("pointerdown",e=>buttons.add(cameraTouch(e)?1:mouseId(e)));
  addEventListener("pointerup",e=>buttons.delete(cameraTouch(e)?1:mouseId(e)));
  addEventListener("pointercancel",()=>buttons.clear());
  addEventListener("pointermove",e=>{ mouse[0]+=e.movementX;mouse[1]+=e.movementY; });
  world.input={
    press(id) { if(!keys.has(id)) down.add(id);keys.add(id); },
    release(id) { keys.delete(id);up.add(id); },
    endFrame(){down.clear();up.clear();mouse=[0,0];}
  };
  const constants={Right:[1,0,0],Up:[0,1,0],Forward:[0,0,1],Zero:[0,0,0],One:[1,1,1],Identity:[0,0,0,1]};
  const initial=t=>!t ? null : t.startsWith("Vector3") ? [0,0,0] : t.startsWith("Quaternion") ? [0,0,0,0] : 0;
  const value=v=>v?.ref ? v.ref[v.key] : v;
  const field=(o,k)=>Array.isArray(o) && "XYZW".includes(k.toUpperCase()) ? "XYZW".indexOf(k.toUpperCase()) : k;
  const equal=(a,b)=>a==null ? b==null : a===b;
  const component=(n,type,create=false,children=false)=>{
    if(type==="Transform") return n;
    if(n.components.has(type)) return n.components.get(type);
    const draw=hooks.draw?.(n), element=hooks.elements?.[n.id];
    if(create || (draw && (type==="MeshFilter" || type==="MeshRenderer")) ||
       (type==="Button" && element?.matches("button")) || (type==="Text" && element?.matches("main > div"))) {
      const c={node:n,type,element,Material:draw ? {Color:draw.color,draw} : null};
      n.components.set(type,c);
      if(type==="RigidBody" || type.endsWith("Collider")) n.rebuild=true;
      return c;
    }
    if(children) for(const child of n.children) {
      const c=component(child,type,false,true);
      if(c) return c;
    }
    return null;
  };
  function native(id,self,args,generic) {
    const dotIndex=id.indexOf("."), type=id.slice(0,dotIndex), method=id.slice(dotIndex+1);
    let key=method.replace(/^(get|set)_/,"");
    const get=method.startsWith("get_");
    if((get || method.startsWith("set_")) && (type==="Transform" && key!=="gameObject" && key!=="enabled" ||
       type.startsWith("Vector") || type==="Quaterniond"))
      key=key[0].toUpperCase()+key.slice(1);
    const [a,b,c]=args, obj=value(self), n=obj?.node??obj;
    if(type==="Math" || type==="MathF") {
      if(key==="Clamp") return Math.max(b,Math.min(c,a));
      if(key==="IEEERemainder") return a-b*Math.round(a/b);
      if(key==="Ceiling") return Math.ceil(a);
      return Math[key.toLowerCase()](...args);
    }
    if(type==="Time") return key==="frameCount" ? world.frame : key==="unscaledTime" ? world.time : world.dt;
    if(type==="Application" && key==="CloseStartupLogo") return document.getElementById("blade-splash")?.close();
    if(type==="Input") {
      if(key==="HasFocus") return +(!document.hidden);
      if(key==="MouseDelta") return mouse;
      return +({GetKey:keys,GetKeyDown:down,GetKeyUp:up,GetMouseButton:buttons}[key].has(a));
    }
    if(type==="RuntimeHelpers") {
      const bytes=Uint8Array.from(atob(b),c=>c.charCodeAt(0));
      const T=({Single:Float32Array,Double:Float64Array,Int32:Int32Array,Byte:Uint8Array})[a.elementType];
      if(!T) throw Error("Unsupported array initializer");
      a.splice(0,a.length,...new T(bytes.buffer));
      return;
    }
    if(type==="Queue") {
      if(key===".ctor") return [];
      if(key==="Count") return obj.length;
      if(key==="Enqueue") return obj.push(a);
      return obj.shift();
    }
    if(type==="Action") return ()=>run(b,[a]);
    if(type==="DefaultInterpolatedStringHandler") {
      if(key===".ctor") self.ref[self.key]={text:""};
      else if(key==="ToStringAndClear") return obj.text;
      else obj.text+=String(a);
      return;
    }
    if(key==="op_Equality") return +equal(a,b);
    if(key==="op_Inequality") return +!equal(a,b);
    if(type==="String") return args.join("");
    if(type==="Console" || type==="Debug") return console.log(...args);
    if(type.startsWith("Vector") || type.startsWith("Quaternion")) {
      if(key===".ctor") {
        const v=args.length===1 ? [a,a,a] : args;
        if(self?.ref) self.ref[self.key]=v;
        return v;
      }
      if(key==="Euler") return euler(Array.isArray(a)?a:args);
      if(key==="FromAxisAngle") return axis(a,b);
      if(key==="op_Implicit" || key==="op_Explicit") return a;
      if(key==="op_UnaryNegation") return scale(a,-1);
      if(key==="op_Addition" || key==="op_Subtraction") return add(a,b,key==="op_Addition"?1:-1);
      if(key==="op_Division") return scale(a,1/b);
      if(key==="op_Multiply") {
        if(a.length===4) return b.length===4?mul(a,b):rotate(a,b);
        if(Array.isArray(a) && Array.isArray(b)) return a.map((v,i)=>v*b[i]);
        return Array.isArray(a)?scale(a,b):scale(b,a);
      }
      if(key==="Dot") return dot(a,b);
      if(key==="Distance") return Math.hypot(...add(a,b,-1));
      if(key==="SqrMagnitude") return dot(obj,obj);
      if(key==="Cross") return cross(a,b);
      if(key==="Lerp") return add(a,add(b,a,-1),c);
      if(key==="Normalized") return unit(obj);
      if(key==="Length" || key==="Magnitude") return Math.hypot(...obj);
      if("XYZW".includes(key)) {
        const k="XYZW".indexOf(key);
        if(!get) obj[k]=a;
        return obj[k];
      }
      return obj?.length===4 && key!=="Identity" ? rotate(obj,constants[key]) : constants[key];
    }
    if(key===".ctor") return;
    if(key==="transform" || key==="Transform" || key==="gameObject") return n;
    if(key==="Scene") return world;
    if(key==="GetComponent" || key==="GetComponentInChildren" || key==="AddComponent")
      return component(n,generic,key==="AddComponent",key==="GetComponentInChildren");
    if(key==="SetActive") { n.active=!!a;world.invalidate(n);return; }
    if(key==="CreateGameObject") return world.spawn(a);
    if(key==="Destroy") return world.destroy(a);
    if(key==="Forward" || key==="Right" || key==="Up") return rotate(pose(n).q,constants[key]);
    if(key==="Name" || key==="name") return get?n.name:n.name=a;
    if(key==="Position" || key==="LocalPosition") {
      if(get) return key==="Position"?pose(n).p:n.p;
      return setPose(n,a,null,key==="LocalPosition");
    }
    if(key==="Rotation" || key==="LocalRotation") {
      if(get) return key==="Rotation"?pose(n).q:n.q;
      return setPose(n,null,a,key==="LocalRotation");
    }
    if(key==="LocalScale") {
      if(get) return n.s;
      if(n.s.some((v,i)=>v!==a[i])) { n.s=a;n.rebuild=true;world.invalidate(n); }
      return;
    }
    if(type==="Mesh") return key==="CreatePrimitive"?a:["Quad","Plane","Cube","Sphere","Capsule","Cylinder"].indexOf(key);
    if(key==="CreatePbr") return {Color:[a??1,b??1,c??1,1]};
    if(key==="Value" || key==="Label") return get?obj.element.textContent:obj.element.textContent=a;
    if(key==="add_Clicked") return (n.clicks??=[]).push(a);
    if(key==="remove_Clicked") return n.clicks=(n.clicks||[]).filter(f=>f!==a);
    if(key==="AddForce" || key==="AddImpulse") { (n.forces??=[]).push([key,a]); return; }
    if(get) return obj[key] ?? (key.endsWith("Velocity")?[0,0,0]:0);
    obj[key]=a;
    if(key==="Color" && obj.draw) obj.draw.color=a;
    if(key==="SharedMesh" || key==="Material") hooks.updateMesh?.(n);
    if(key.endsWith("Velocity")) n.velocityDirty=true;
    if(["Radius","Size","Restitution","Mass","Friction","GravityScale"].includes(key)) n.rebuild=true;
  }
  const binary={
    add:(a,b)=>a+b,sub:(a,b)=>a-b,mul:(a,b)=>a*b,div:(a,b)=>a/b,rem:(a,b)=>a%b,and:(a,b)=>a&b,or:(a,b)=>a|b,
    xor:(a,b)=>a^b,shl:(a,b)=>a<<b,shr:(a,b)=>a>>b,"shr.un":(a,b)=>a>>>b,
    ceq:(a,b)=>+equal(a,b),cgt:(a,b)=>+(a>b),"cgt.un":(a,b)=>+(b==null?a!=null:a>b),clt:(a,b)=>+(a<b),"clt.un":(a,b)=>+(a<b)
  };
  const jump={beq:equal,"bne.un":(a,b)=>!equal(a,b),bgt:(a,b)=>a>b,bge:(a,b)=>a>=b,blt:(a,b)=>a<b,ble:(a,b)=>a<=b};
  let budget;
  function run(id,args,depth=0) {
    if(!depth) budget=200000;
    const m=code.Methods[id], locals=m.locals.map(initial), stack=[];
    const pop=()=>stack.pop(), push=v=>stack.push(v);
    for(let pc=0;pc<m.ops.length;) {
      if(--budget<0 || depth>100) throw Error("C# execution limit in "+m.name);
      const [op,x]=m.ops[pc++];
      if(binary[op]) { const b=pop(); push(binary[op](pop(),b)); continue; }
      const branch=jump[op]||jump[op.replace(".un","")];
      if(branch) { const b=pop(); if(branch(pop(),b)) pc=x; continue; }
      switch(op) {
        case "ret": return pop();
        case "nop": case "box": break;
        case "ldnull": push(null); break;
        case "ldftn": push(x[0]);break;
        case "ldstr": case "ldtoken": case "ldc.i4": case "ldc.i8": case "ldc.r4": case "ldc.r8": push(x);break;
        case "ldarg": push(args[x]);break;
        case "ldloc": push(locals[x]);break;
        case "starg": args[x]=pop();break;
        case "stloc": locals[x]=pop();break;
        case "ldloca": case "ldarga": push({ref:op==="ldloca"?locals:args,key:x});break;
        case "ldsfld": push(constants[x]);break;
        case "ldfld": case "ldflda": {
          const o=value(pop()),k=field(o,x);push(op==="ldfld"?o[k]:{ref:o,key:k});break;
        }
        case "stfld": { const v=pop(),o=value(pop());o[field(o,x)]=v;break; }
        case "ldobj": push(value(pop()));break;
        case "stobj": case "initobj": { const v=op==="stobj"?pop():initial(x),r=pop();r.ref[r.key]=v;break; }
        case "dup": push(stack.at(-1));break;
        case "pop": pop();break;
        case "neg": push(-pop());break;
        case "not": push(~pop());break;
        case "br": pc=x;break;
        case "brtrue": if(pop()) pc=x;break;
        case "brfalse": if(!pop()) pc=x;break;
        case "switch": pc=x[pop()]??pc;break;
        case "call": case "callvirt": case "newobj": {
          const [fn,count,instance,result,generic]=x, argv=stack.splice(stack.length-count);
          const self=op==="newobj" && typeof fn==="number" ? Object.create(null) : instance && op!=="newobj" ? pop() : null;
          const v=typeof fn==="number"?run(fn,instance?[self,...argv]:argv,depth+1):native(fn,self,argv,generic);
          if(result || op==="newobj") push(op==="newobj" && typeof fn==="number"?self:v);
          break;
        }
        case "newarr": {
          const len=pop();
          if(len>1000000) throw Error("C# array size limit");
          const a=new Array(len).fill(0);a.elementType=x;push(a);break;
        }
        case "ldlen": push(pop().length);break;
        default:
          if(op.startsWith("stelem")) {const v=pop(),i=pop();pop()[i]=v;}
          else if(op.startsWith("ldelem")) {const i=pop();push(pop()[i]);}
          else if(op==="conv.r4") push(Math.fround(pop()));
          else if(op==="conv.i4" || op==="conv.i") push(pop()|0);
          else if(op==="conv.u4" || op==="conv.u") push(pop()>>>0);
          else if(op==="conv.i8" || op==="conv.u8") push(Math.trunc(pop()));
      }
    }
  }
  for(const b of world.data.bindings.filter(b=>b.type.startsWith("script:"))) {
    const name=b.type.slice(7), cls=code.Classes[name], node=nodes[b.node];
    const s=Object.assign(Object.create(null),{node,enabled:true,live:false,call(method,...args) {
      if(Object.hasOwn(cls.callbacks,method)) {
        try { return run(cls.callbacks[method],[s,...args]); }
        catch(e) { throw Error(name+"."+method+": "+e.message,{cause:e}); }
      }
    }});
    for(const [k,t] of Object.entries(cls.fields)) s[k]=initial(t);
    s.call(".ctor");
    for(const [k,v] of Object.entries(b.fields)) {
      const val=typeof v==="object" && v && "X" in v ? ("W" in v?[v.X,v.Y,v.Z,v.W]:world.vec(v)) : v;
      if(Object.hasOwn(cls.setters,k)) run(cls.setters[k],[s,val]);
      else if(Object.hasOwn(cls.aliases,k)) s[cls.aliases[k]]=val;
    }
    node.components.set(name.split(".").at(-1),s);
    world.scripts.push(s);
  }
};
