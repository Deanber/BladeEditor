// Single-threaded Jolt. WASM is local to the build and needs no worker, CDN or cross-origin isolation.
BladePlayback.physics = async world => {
  "use strict";
  const J=await BladeJolt();
  const {nodes,pose,setPose,vec,point,mul,rotate,axis,hooks}=world;
  const settings=new J.JoltSettings();
  settings.mMaxWorkerThreads=0;
  const pairs=new J.ObjectLayerPairFilterTable(2);
  pairs.EnableCollision(0,1);
  pairs.EnableCollision(1,1);
  const layers=new J.BroadPhaseLayerInterfaceTable(2,2);
  for(const i of [0,1]) {
    const layer=new J.BroadPhaseLayer(i);
    layers.MapObjectToBroadPhaseLayer(i,layer);
    J.destroy(layer);
  }
  settings.mObjectLayerPairFilter=pairs;
  settings.mBroadPhaseLayerInterface=layers;
  settings.mObjectVsBroadPhaseLayerFilter=new J.ObjectVsBroadPhaseLayerFilterTable(layers,2,pairs,2);
  const jolt=new J.JoltInterface(settings);
  J.destroy(settings);
  const system=jolt.GetPhysicsSystem(), bodies=system.GetBodyInterface();
  const read=v=>[v.GetX(),v.GetY(),v.GetZ()];
  const owned=[];
  function keep(v) { owned.push(v);return v; }
  function release() { while(owned.length) J.destroy(owned.pop()); }
  const V=v=>keep(new J.Vec3(...v)), R=v=>keep(new J.RVec3(...v)), Q=q=>keep(new J.Quat(...q));
  function meshShape(n,c,s) {
    const meshes=hooks.geometry(n);
    if(!meshes.length) throw Error(n.name+" has no collision geometry");
    const hull=c.Convex && c.type==="MeshCollider";
    const list=hull?null:keep(new J.TriangleList());
    let recipe=hull?keep(new J.ConvexHullShapeSettings()):null;
    const a=V([0,0,0]), b=V([0,0,0]), d=V([0,0,0]);
    for(const {vertices:v,indices:idx} of meshes) {
      function vertex(out,i) { out.Set(v[5*i]*s[0],v[5*i+1]*s[1],v[5*i+2]*s[2]); }
      if(hull) {
        for(let i=0;i<v.length/5;i++) { vertex(a,i);recipe.mPoints.push_back(a); }
      } else {
        for(let i=0;i+2<(idx.length || v.length/5);i+=3) {
          vertex(a,idx[i]??i); vertex(b,idx[i+1]??i+1); vertex(d,idx[i+2]??i+2);
          const triangle=new J.Triangle(a,b,d,0);
          list.push_back(triangle);
          J.destroy(triangle);
        }
      }
    }
    if(!hull) recipe=keep(new J.MeshShapeSettings(list));
    const result=recipe.Create();
    if(!result.IsValid()) throw Error("Invalid Jolt mesh for "+n.name+": "+result.GetError().c_str());
    const shape=result.Get();
    shape.AddRef();
    result.Clear();
    return shape;
  }
  function create(n) {
    const c=[...n.components.values()].find(x=>x.type?.endsWith("Collider"));
    if(!c || n.body || !pose(n).active) return;
    const rigid=n.components.get("RigidBody"), tr=pose(n), s=tr.s;
    const motion=rigid ? (rigid.Motion??"Dynamic") : "Static";
    const dynamic=motion==="Dynamic", fixed=motion==="Static";
    const radius=(c.Radius??.5)*Math.max(s[0],s[2]), h=(c.Height??2)*s[1]/2;
    let shape,retain=false;
    switch(c.type) {
      case "BoxCollider": {
        const half=vec(c.Size||[1,1,1]).map((v,i)=>v*s[i]*.5);
        shape=new J.BoxShape(V(half),Math.min(.05,Math.min(...half)*.5));break;
      }
      case "SphereCollider": shape=new J.SphereShape((c.Radius??.5)*Math.max(...s));break;
      case "CapsuleCollider": shape=h>radius?new J.CapsuleShape(h-radius,radius):new J.SphereShape(radius);break;
      case "CylinderCollider": shape=new J.CylinderShape(h,radius,Math.min(.05,radius*.5,h*.5));break;
      case "TerrainCollider": case "MeshCollider":
        if(dynamic && !c.Convex) throw Error(n.name+": dynamic mesh colliders must be convex");
        shape=meshShape(n,c,s);retain=true;break;
      default: throw Error("Unsupported Jolt shape "+c.type);
    }
    const info=keep(new J.BodyCreationSettings(shape,R(tr.p),Q(tr.q),J["EMotionType_"+motion],fixed?0:1));
    if(retain) shape.Release();
    info.mFriction=c.Friction??.5;
    info.mRestitution=c.Restitution??0;
    info.mGravityFactor=rigid?.GravityScale??1;
    if(dynamic) {
      info.mOverrideMassProperties=J.EOverrideMassProperties_CalculateInertia;
      info.mMassPropertiesOverride.mMass=rigid.Mass??1;
    }
    const body=bodies.CreateBody(info);
    if(!body || !J.getPointer(body)) throw Error("Jolt body creation failed: "+n.name);
    bodies.AddBody(body.GetID(),fixed?J.EActivation_DontActivate:J.EActivation_Activate);
    n.body={body,dynamic,rigid,fixed};
    n.velocityDirty=dynamic;
    n.teleport=n.rebuild=false;
    release();
  }
  function hinge(n) {
    const c=n.components.get("HingeJoint");
    if(!c || !n.body || n.joint) return;
    // Joint frames use Quaterniond.FromEulerDegrees (roll X, pitch Y, yaw Z).
    const [pitch,yaw,roll]=vec(c.AxisAngles||[0,0,0]).map(v=>v*Math.PI/180);
    const tr=pose(n), q=mul(tr.q,mul(mul(axis([0,0,1],yaw),axis([0,1,0],pitch)),axis([1,0,0],roll)));
    const anchor=point(tr.m,vec(c.Anchor||[0,0,0]));
    const h=keep(new J.HingeConstraintSettings());
    h.mSpace=J.EConstraintSpace_WorldSpace;
    h.mPoint1=h.mPoint2=R(anchor);
    h.mHingeAxis1=h.mHingeAxis2=V(rotate(q,[0,1,0]));
    h.mNormalAxis1=h.mNormalAxis2=V(rotate(q,[1,0,0]));
    if(c.UseLimits) { h.mLimitsMin=c.MinAngle*Math.PI/180;h.mLimitsMax=c.MaxAngle*Math.PI/180; }
    const other=nodes[c.links?.ConnectedBody ?? c.links?._connectedBody];
    n.joint=h.Create(n.body.body,other?.body?.body || J.JoltInterface.prototype.sGetFixedToWorldBody());
    system.AddConstraint(n.joint);
    release();
  }
  function remove(n) {
    if(!n.body) return;
    for(const owner of nodes) if(owner.joint && (owner===n ||
      Object.values(owner.components.get("HingeJoint")?.links??{}).includes(n.id))) {
      system.RemoveConstraint(owner.joint); owner.joint=null;
    }
    const id=n.body.body.GetID();
    bodies.RemoveBody(id); bodies.DestroyBody(id);
    n.body=null;
  }
  function step(dt) {
    for(const n of nodes) {
      if(n.dead) continue;
      if(n.body && (!pose(n).active || n.rebuild)) remove(n);
      if(!n.body) create(n);
    }
    for(const n of nodes) if(n.body) {
      hinge(n);
      const {body,dynamic,rigid,fixed}=n.body, id=body.GetID();
      if(n.teleport) {
        const tr=pose(n);
        if(!dynamic && !fixed) bodies.MoveKinematic(id,R(tr.p),Q(tr.q),dt);
        else bodies.SetPositionAndRotation(id,R(tr.p),Q(tr.q),fixed?J.EActivation_DontActivate:J.EActivation_Activate);
        n.teleport=false;
      }
      if(dynamic && n.velocityDirty) {
        if(rigid.LinearVelocity) bodies.SetLinearVelocity(id,V(vec(rigid.LinearVelocity)));
        if(rigid.AngularVelocity) bodies.SetAngularVelocity(id,V(vec(rigid.AngularVelocity)));
        n.velocityDirty=false;
      }
      if(dynamic && n.forces) for(const [action,v] of n.forces.splice(0)) bodies[action](id,V(v));
      release();
    }
    jolt.Step(dt,1);
    for(const n of nodes) if(n.body?.dynamic) {
      const {body,rigid}=n.body, q=body.GetRotation();
      setPose(n,read(body.GetPosition()),[...read(q),q.GetW()],false,true);
      rigid.LinearVelocity=read(body.GetLinearVelocity());
      rigid.AngularVelocity=read(body.GetAngularVelocity());
    }
  }
  for(const n of nodes) create(n);
  for(const n of nodes) hinge(n);
  return {step,remove,dispose(){ release(); J.destroy(jolt); }};
};
