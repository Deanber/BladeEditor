// Transform hierarchy, fixed clock and callback scheduling shared by Web scenes and Pages.
globalThis.BladePlayback = (() => {
  "use strict";
  const vec = v => Array.isArray(v) ? v : [v.X ?? v.x, v.Y ?? v.y, v.Z ?? v.z];
  const add = (a,b,k=1) => a.map((v,i)=>v+b[i]*k);
  const scale = (v,k) => v.map(x=>x*k);
  const dot = (a,b) => a.reduce((s,x,i)=>s+x*b[i],0);
  const cross = ([x,y,z],[a,b,c]) => [y*c-z*b,z*a-x*c,x*b-y*a];
  const unit = v => scale(v,1/(Math.hypot(...v)||1));
  const mul = ([x,y,z,w],[a,b,c,d]) => [w*a+x*d+y*c-z*b,w*b+y*d+z*a-x*c,w*c+z*d+x*b-y*a,w*d-x*a-y*b-z*c];
  const inv = ([x,y,z,w]) => [-x,-y,-z,w];
  const rotate = (q,v) => mul(mul(q,[...v,0]),inv(q)).slice(0,3);
  const axis = (a,r) => [...scale(unit(a),Math.sin(r/2)),Math.cos(r/2)];
  const euler = ([x,y,z]) => mul(mul(axis([0,1,0],y*Math.PI/180),axis([1,0,0],x*Math.PI/180)),axis([0,0,1],z*Math.PI/180));
  const matrix = (p,q,s) => [...rotate(q,[s[0],0,0]),0,...rotate(q,[0,s[1],0]),0,...rotate(q,[0,0,s[2]]),0,...p,1];
  const point = (m,[x,y,z],w=1) => [0,1,2].map(i=>m[i]*x+m[i+4]*y+m[i+8]*z+m[i+12]*w);
  function product(a,b) {
    const m = new Array(16);
    for(let j=0;j<16;j+=4) for(let i=0;i<4;i++)
      m[j+i]=a[i]*b[j]+a[i+4]*b[j+1]+a[i+8]*b[j+2]+a[i+12]*b[j+3];
    return m;
  }
  function inverse(m) {
    const [a,b,c] = [0,4,8].map(i=>m.slice(i,i+3));
    const det = dot(a,cross(b,c));
    if (Math.abs(det)<1e-15) throw Error("Singular parent transform");
    const [x,y,z] = [cross(b,c),cross(c,a),cross(a,b)].map(v=>scale(v,1/det));
    const p=m.slice(12,15);
    return [x[0],y[0],z[0],0,x[1],y[1],z[1],0,x[2],y[2],z[2],0,-dot(x,p),-dot(y,p),-dot(z,p),1];
  }
  async function create(data, hooks={}) {
    const nodes=[], motions=[], scripts=[], free=[];
    const world = {nodes, data, hooks, vec, add, scale, dot, cross, unit, mul, rotate, axis, euler, point, product, inverse, pose,
      setPose, spawn, destroy, scripts, time:0, dt:0, frame:0};
    function spawn(name, initial={}) {
      const n={name,id:free.pop()??nodes.length,parent:-1,active:true,p:[0,0,0],q:[0,0,0,1],s:[1,1,1],
        ...initial, children:[], components:new Map(), dirty:true};
      nodes[n.id]=n;
      return n;
    }
    for(const n of data.nodes) spawn(n.name,n);
    function pose(n) {
      if(!n.dirty && n.world) return n.world;
      const local=matrix(n.p,n.q,n.s), p=nodes[n.parent], parent=p && pose(p);
      const m=parent ? product(parent.m,local) : local;
      n.dirty=false;
      return n.world={m,p:m.slice(12,15),q:parent ? mul(parent.q,n.q) : n.q,
        s:[0,4,8].map(i=>Math.hypot(...m.slice(i,i+3))),active:n.active && (!parent || parent.active)};
    }
    function invalidate(n) {
      if(n.dirty) return;
      n.dirty=true;
      for(const child of n.children) invalidate(child);
    }
    world.invalidate=invalidate;
    for(const n of nodes) n.children=[];
    for(const n of nodes) nodes[n.parent]?.children.push(n);
    function setPose(n,p,q,local=false,physics=false) {
      const parent=!local && nodes[n.parent] && pose(nodes[n.parent]);
      if(p) n.p=parent ? point(inverse(parent.m),p) : p;
      if(q) n.q=unit(parent ? mul(inv(parent.q),q) : q);
      if(!physics) n.teleport=true;
      invalidate(n);
    }
    function destroy(n) {
      if(!n || n.dead) return;
      n.dead=true; n.active=false;
      for(const child of n.children) destroy(child);
      for(const s of scripts.filter(s=>s.node===n)) { if(s.live) s.call("OnDisable"); s.call("OnDestroy"); s.live=false; }
      world.physics?.remove(n);
      hooks.remove?.(n);
      if(n.id>=data.nodes.length) free.push(n.id);
      invalidate(n);
    }
    for(const b of data.bindings) {
      const n=nodes[b.node], f=b.fields;
      if(b.type==="spin" || b.type==="bob") motions.push({n, f, a:unit(vec(f.Axis)), start:n.p, spin:b.type==="spin"});
      else if(!b.type.startsWith("script:")) {
        const type=b.type[0].toUpperCase()+b.type.slice(1);
        n.components.set(type,{...f,type,node:n,links:b.links});
      }
    }
    if(data.code) BladePlayback.scripts(world);
    if(data.animations.length) world.animate=BladePlayback.animation(world);
    if(data.physics) world.physics=await BladePlayback.physics(world);
    function lifecycle() {
      for (const s of scripts) {
        if(s.node.dead) continue;
        const active=!!s.enabled && pose(s.node).active;
        if(active && !s.awake) { s.awake=true; s.call("Awake"); }
        if(s.live!==active) { s.live=active; s.call(active ? "OnEnable" : "OnDisable"); }
      }
      for(const s of scripts) if(s.live && !s.started) { s.started=true; s.call("Start"); }
    }
    function invoke(name,dt) { for(const s of scripts) if(s.live && !s.node.dead) s.call(name,dt); }
    let remainder=0;
    const fixed=1/60;
    function advance(delta) {
      const dt=Math.min(.1,Math.max(0,delta));
      world.time+=dt;
      world.dt=dt;
      world.frame++;
      lifecycle();
      if(!data.page) {
        remainder+=dt;
        while(remainder>=fixed) {
          world.dt=fixed;
          invoke("FixedUpdate",fixed);
          world.physics?.step(fixed);
          remainder-=fixed;
        }
      }
      world.dt=dt;
      invoke("Update",dt);
      for(const {n,f,a,start,spin} of motions) if(pose(n).active) {
        if(spin) setPose(n,null,mul(n.q,axis(a,f.DegreesPerSecond*dt*Math.PI/180)),true);
        else setPose(n,add(start,a,f.Amplitude*Math.sin(2*Math.PI*f.Frequency*world.time)),null,true);
      }
      invoke("LateUpdate",dt);
      world.animate?.(dt);
      world.input?.endFrame();
      hooks.sync?.(world);
    }
    world.advance=advance;
    world.camera=nodes[data.camera];
    world.scriptCamera=scripts.some(s=>s.node===world.camera);
    addEventListener("pagehide",e=>{
      if(e.persisted) return;
      for(const n of nodes) destroy(n);
      world.physics?.dispose();
    });
    advance(0);
    return world;
  }
  async function startPage() {
    try {
      const payload=document.getElementById("blade-page");
      const data=payload.dataset.key ? await bladeReadPayload(payload) : JSON.parse(payload.textContent);
      payload.remove();
      const main=document.querySelector("main");
      const elements=[main,...main.children];
      const initial=elements.map(e=>e.style.transform);
      const world=await create(data,{elements,sync({nodes}) {
        for(const n of nodes) {
          const e=elements[n.id];
          if(!e) continue;
          if(n.id) e.hidden=!n.active;
          if(n.id) e.style.transform=initial[n.id]+" translate("+n.p[0]+"px,"+n.p[1]+"px) rotate("+
            (2*Math.atan2(n.q[2],n.q[3]))+"rad) scale("+n.s[0]+","+n.s[1]+")";
        }
      }});
      main.addEventListener("blade-action",e=>{
        const n=world.nodes[e.detail.index+1];
        for(const fn of n.clicks||[]) fn();
        for(const owner of [n,world.nodes[0]])
          for(const s of world.scripts) if(s.live && s.node===owner) s.call("OnAction",e.detail.action);
      });
      let last=performance.now();
      function tick(time) { world.advance((time-last)/1000); last=time; requestAnimationFrame(tick); }
      requestAnimationFrame(tick);
    } catch(error) { document.body.append("Web C#: "+error.message); console.error(error); }
  }
  return {create,startPage};
})();
