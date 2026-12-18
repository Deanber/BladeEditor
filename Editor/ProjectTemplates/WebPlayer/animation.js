// Same uniform clip sampling and four bone weights per vertex as ModelAnimation.LateUpdate.
BladePlayback.animation = world => {
  "use strict";
  const {nodes,data,hooks,pose,unit,inverse,product,invalidate}=world;
  function slerp(a,b,t) {
    let d=world.dot(a,b);
    if(d<0) { b=b.map(v=>-v);d=-d; }
    if(d>.9995) return unit(a.map((v,i)=>v+t*(b[i]-v)));
    const r=Math.acos(d), s=Math.sin(r);
    const x=Math.sin((1-t)*r)/s, y=Math.sin(t*r)/s;
    return a.map((v,i)=>x*v+y*b[i]);
  }
  function sample(track,fraction) {
    const n=nodes[track.node], frames=track.frames, cursor=fraction*(frames.length-1);
    const i=Math.floor(cursor), t=cursor-i, a=frames[i], b=frames[i+1]??a;
    const lerp=start=>[start,start+1,start+2].map(j=>a[j]+(b[j]-a[j])*t);
    n.p=lerp(0);
    n.q=slerp(a.slice(3,7),b.slice(3,7),t);
    n.s=lerp(7);
    invalidate(n);
    n.teleport=true;
  }
  function skin(binding) {
    const n=nodes[binding.node], target=hooks.skin(n);
    if(!target) return ()=>{};
    const {vertices,normals}=target.src, output=vertices.slice(), directions=normals?.slice();
    const {joints,weights,bones}=binding;
    if(joints.length!==vertices.length/5*4 || weights.length!==joints.length ||
       bones.some(b=>b.bind.length!==16) || joints.some(i=>i>=bones.length)) throw Error("Invalid skin: "+n.name);
    return ()=>{
      const fromWorld=inverse(pose(n).m);
      const matrices=bones.map(b=>product(fromWorld,product(pose(nodes[b.node]).m,b.bind)));
      const normalMatrices=normals && matrices.map(inverse);
      for(let i=0;i<vertices.length/5;i++) {
        const j=i*5, k=i*3;
        let x=0,y=0,z=0,nx=0,ny=0,nz=0,sum=0;
        for(let slot=i*4;slot<i*4+4;slot++) {
          const w=weights[slot];
          if(w===0) continue;
          const index=joints[slot], m=matrices[index];
          const a=vertices[j],b=vertices[j+1],c=vertices[j+2];
          x+=w*(a*m[0]+b*m[4]+c*m[8]+m[12]);
          y+=w*(a*m[1]+b*m[5]+c*m[9]+m[13]);
          z+=w*(a*m[2]+b*m[6]+c*m[10]+m[14]);
          if(normals) {
            const r=normalMatrices[index], u=normals[k], v=normals[k+1], t=normals[k+2];
            nx+=w*(u*r[0]+v*r[1]+t*r[2]);
            ny+=w*(u*r[4]+v*r[5]+t*r[6]);
            nz+=w*(u*r[8]+v*r[9]+t*r[10]);
          }
          sum+=w;
        }
        if(sum===0) continue;
        output[j]=x;output[j+1]=y;output[j+2]=z;
        if(directions) {
          const length=Math.hypot(nx,ny,nz)||1;
          directions[k]=nx/length;directions[k+1]=ny/length;directions[k+2]=nz/length;
        }
      }
      target.write(output,directions);
    };
  }
  const clips=data.animations.map(a=>({...a,time:0,apply:a.skins.map(skin)}));
  return dt=>{
    for(const clip of clips) {
      if(!pose(nodes[clip.node]).active) continue;
      clip.time+=dt;
      const t=clip.duration>0 ? clip.time/clip.duration : 0;
      for(const track of clip.tracks) sample(track,clip.loop?t%1:Math.min(t,1));
      for(const apply of clip.apply) apply();
    }
  };
};
