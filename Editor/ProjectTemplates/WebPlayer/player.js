// Blade's +Z-forward world maps to WebGL clip space in the vertex shader.
(() => {
  "use strict";
  const canvas = document.querySelector("canvas");
  const status = document.getElementById("status");
  const gl = canvas.getContext("webgl2", { alpha: false, antialias: true });
  const add = (a,b,k=1) => a.map((v,i) => v + b[i]*k);
  const cross = (a,b) => [a[1]*b[2]-a[2]*b[1], a[2]*b[0]-a[0]*b[2], a[0]*b[1]-a[1]*b[0]];
  const dot = (a,b) => a[0]*b[0]+a[1]*b[1]+a[2]*b[2];
  const unit = v => { const n = Math.hypot(...v) || 1; return v.map(x => x/n); };
  const clamp = (x,min,max) => Math.max(min, Math.min(max,x));

  function program(vertex, fragment) {
    const p = gl.createProgram();
    for (const [type, source] of [[gl.VERTEX_SHADER,vertex],[gl.FRAGMENT_SHADER,fragment]]) {
      const shader = gl.createShader(type);
      gl.shaderSource(shader, "#version 300 es\nprecision highp float;\n" + source);
      gl.compileShader(shader);
      if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS)) throw Error(gl.getShaderInfoLog(shader));
      gl.attachShader(p, shader);
      gl.deleteShader(shader);
    }
    gl.linkProgram(p);
    if (!gl.getProgramParameter(p, gl.LINK_STATUS)) throw Error(gl.getProgramInfoLog(p));
    const locations = {};
    for (let i = 0; i < gl.getProgramParameter(p, gl.ACTIVE_UNIFORMS); ++i) {
      const name = gl.getActiveUniform(p,i).name;
      locations[name] = gl.getUniformLocation(p,name);
    }
    return { use() { gl.useProgram(p); }, ...locations };
  }

  function bytes(data) {
    if (Uint8Array.fromBase64) return Uint8Array.fromBase64(data);
    const source = atob(data);
    const buffer = new Uint8Array(source.length);
    for (let i = 0; i < buffer.length; ++i) buffer[i] = source.charCodeAt(i);
    return buffer;
  }

  function uploadMesh(mesh, retain=false) {
    const vertices = mesh.vertices instanceof Float32Array ? mesh.vertices : new Float32Array(bytes(mesh.vertices).buffer);
    const indices = mesh.indices instanceof Uint32Array ? mesh.indices : new Uint32Array(bytes(mesh.indices).buffer);
    const normals = !mesh.normals ? null : mesh.normals instanceof Float32Array ? mesh.normals : new Float32Array(bytes(mesh.normals).buffer);
    const low = [Infinity,Infinity,Infinity], high = [-Infinity,-Infinity,-Infinity];
    for (let i=0; i<vertices.length; i+=5) {
      for (let j=0; j<3; j++) {
        low[j] = Math.min(low[j], vertices[i+j]);
        high[j] = Math.max(high[j], vertices[i+j]);
      }
    }
    const vao = gl.createVertexArray();
    gl.bindVertexArray(vao);
    function upload(target, data) {
      const buffer=gl.createBuffer();
      gl.bindBuffer(target, buffer);
      gl.bufferData(target, data, gl.STATIC_DRAW);
      return buffer;
    }
    const vertexBuffer=upload(gl.ARRAY_BUFFER, vertices);
    gl.enableVertexAttribArray(0);
    gl.vertexAttribPointer(0,3,gl.FLOAT,false,20,0);
    gl.enableVertexAttribArray(1);
    gl.vertexAttribPointer(1,2,gl.FLOAT,false,20,12);
    let normalBuffer;
    if (normals) {
      normalBuffer=upload(gl.ARRAY_BUFFER, normals);
      gl.enableVertexAttribArray(2);
      gl.vertexAttribPointer(2,3,gl.FLOAT,false,12,0);
    }
    if (indices.length) upload(gl.ELEMENT_ARRAY_BUFFER, indices);
    gl.bindVertexArray(null);
    return { vao, low, high, indexed: indices.length > 0, count: indices.length || vertices.length/5,
      ...(retain ? {vertices,indices,normals,vertexBuffer,normalBuffer} : {}) };
  }

  function uploadTexture(image) {
    const texture = gl.createTexture();
    gl.bindTexture(gl.TEXTURE_2D, texture);
    gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, image.width, image.height, 0, gl.RGBA, gl.UNSIGNED_BYTE, bytes(image.pixels));
    gl.generateMipmap(gl.TEXTURE_2D);
    gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR);
    return texture;
  }

  function sceneBounds(draws, meshes) {
    if (!draws.length) return { center:[0,0,0], radius:1 };
    const low = [Infinity,Infinity,Infinity], high = [-Infinity,-Infinity,-Infinity];
    for (const draw of draws) {
      const b = meshes[draw.geometry], m = draw.matrix;
      for (let j=0; j<3; ++j) {
        let lo = m[12+j], hi = lo;
        for (let i=0; i<3; ++i) {
          const a = m[4*i+j]*b.low[i], c = m[4*i+j]*b.high[i];
          lo += Math.min(a,c);
          hi += Math.max(a,c);
        }
        low[j] = Math.min(low[j],lo);
        high[j] = Math.max(high[j],hi);
      }
    }
    return { center: add(low, high).map(x => x/2), radius: Math.max(.01, Math.hypot(...add(high,low,-1))/2) };
  }

  async function start(scene) {
    const sky = program(`
      out vec2 screen;
      void main() {
        screen = vec2((gl_VertexID << 1) & 2, gl_VertexID & 2)*2.0-1.0;
        gl_Position = vec4(screen,1.,1.);
      }`, `
      in vec2 screen;
      uniform mat3 basis;
      uniform vec3 zenith, horizon, ground, sun;
      uniform vec4 lens;
      uniform float intensity;
      out vec4 color;
      void main() {
        vec3 ray = normalize(basis*vec3(screen*lens.xy+lens.zw,1.));
        vec3 rgb = mix(horizon, ray.y > 0. ? zenith : ground, pow(abs(ray.y),.55));
        rgb += vec3(1.,.86,.62)*pow(max(dot(ray,sun),0.),420.)*.85;
        color = vec4(pow(max(rgb*intensity,vec3(0.)),vec3(1./2.2)),1.);
      }`);
    const mesh = program(`
      layout(location=0) in vec3 position;
      layout(location=1) in vec2 uv;
      layout(location=2) in vec3 normal;
      uniform mat4 model;
      uniform mat3 basis;
      uniform vec3 eye, clip;
      uniform vec4 lens, uvTransform;
      out vec3 world, n;
      out vec2 texcoord;
      void main() {
        world = (model*vec4(position,1.)).xyz;
        n = transpose(inverse(mat3(model)))*normal;
        texcoord = uv*uvTransform.xy+uvTransform.zw;
        vec3 local = transpose(basis)*(world-eye);
        float w = clip.z > 0. ? 1. : local.z;
        float depth = (local.z-clip.x)/(clip.y-clip.x);
        float z = (clip.z > 0. ? depth : depth*clip.y)*2.-w;
        gl_Position = vec4((local.xy-lens.zw*w)/lens.xy,z,w);
      }`, `
      in vec3 world, n;
      in vec2 texcoord;
      uniform vec3 eye, sun, lightColor, emission;
      uniform float ambient, cutoff, roughness, metallic;
      uniform vec4 tint;
      uniform sampler2D albedo;
      uniform bool textured, srgb, unlit;
      out vec4 color;
      void main() {
        vec3 face = cross(dFdy(world),dFdx(world));
        vec3 normal = dot(n,n)>1e-8 ? normalize(n) : normalize(face);
        if (dot(normal,eye-world)<0.) normal = -normal;
        vec4 base = textured ? texture(albedo,texcoord) : vec4(1.);
        if (srgb) base.rgb = pow(base.rgb, vec3(2.2));
        base *= tint;
        if (base.a < cutoff) discard;
        vec3 rgb = base.rgb;
        if (!unlit) {
          float diff = max(dot(normal,sun),0.);
          vec3 halfVector = normalize(normalize(eye-world)+sun);
          float spec = pow(max(dot(normal,halfVector),0.),mix(128.,4.,roughness));
          vec3 f0 = mix(vec3(.04),base.rgb,metallic);
          rgb = base.rgb*ambient + lightColor*diff*(base.rgb*(1.-metallic*.75)+f0*spec*(1.-roughness));
        }
        color = vec4(pow(max(rgb+emission,vec3(0.)),vec3(1./2.2)),base.a);
      }`);

    const meshes = scene.meshes.map(m=>uploadMesh(m,!!scene.runtime)), textures = scene.textures.map(uploadTexture);
    // Keep only GPU resources and draw metadata in the frame loop.
    scene.meshes = scene.textures = null;
    const { center, radius } = sceneBounds(scene.draws, meshes);
    const light = scene.light || { direction:unit([.4,.85,-.5]), color:[1,1,1], intensity:2 };
    const topology = [gl.TRIANGLES, gl.TRIANGLE_STRIP, gl.LINES, gl.LINE_STRIP];
    const draws = scene.draws.sort((a,b) => Number(a.blend)-Number(b.blend));
    let view, distance, dirty = true, playback, previousCamera;
    function frame() {
      const forward = unit([.42,-.38,1]);
      const halfHeight = .55;
      const tangent = halfHeight*Math.min(1,canvas.clientWidth / Math.max(1,canvas.clientHeight));
      distance = radius*1.12/Math.sin(Math.atan(tangent));
      view = { forward, up:[0,1,0], eye:add(center,forward,-distance), ortho:false,
        halfHeight, shift:[0,0], near:radius*.001, far:distance+radius*100 };
      dirty = true;
    }
    function reset() {
      if (!scene.camera) return frame();
      view = { ...scene.camera, eye:[0,0,0] };
      distance = Math.max(dot(center,view.forward), radius*.25, view.near*4);
      dirty = true;
    }
    reset();
    if (scene.runtime) {
      const forNode=n=>draws.filter(d=>d.node===n.id);
      const hooks={
        draw:n=>draws.find(d=>d.node===n.id),
        geometry:n=>forNode(n).map(d=>meshes[d.geometry]),
        remove(n) { for(const d of forNode(n)) draws.splice(draws.indexOf(d),1); },
        updateMesh(n) {
          const primitive=n.components.get("MeshFilter")?.SharedMesh;
          const renderer=n.components.get("MeshRenderer");
          if(!renderer) return;
          let d=hooks.draw(n);
          if(!d) {
            if(primitive==null) return;
            d={node:n.id,topology:0,cull:0,depthTest:true,depthWrite:true,blend:false,
              color:[1,1,1,1],emission:[0,0,0],metallic:0,roughness:.5,cutoff:-1,texture:-1,uv:[1,1,0,0]};
            draws.push(d);
          }
          if(primitive!=null) d.geometry=scene.primitives[primitive];
          if(renderer.Material) { d.color=renderer.Material.Color;renderer.Material.draw=d; }
        },
        skin(n) {
          const d=hooks.draw(n);
          if(!d) return null;
          const src=meshes[d.geometry], out=uploadMesh(src,true);
          d.geometry=meshes.push(out)-1;
          return {src,write(vertices,normals) {
            gl.bindBuffer(gl.ARRAY_BUFFER,out.vertexBuffer);gl.bufferSubData(gl.ARRAY_BUFFER,0,vertices);
            if(normals) { gl.bindBuffer(gl.ARRAY_BUFFER,out.normalBuffer);gl.bufferSubData(gl.ARRAY_BUFFER,0,normals); }
          }};
        },
        sync(world) {
          for(const draw of draws) {
            const tr=world.pose(world.nodes[draw.node]);
            draw.hidden=!tr.active;
            if(draw.transform===tr) continue;
            draw.transform=tr;
            draw.matrix=tr.m.slice();
            for(let i=0;i<3;i++) draw.matrix[12+i]-=scene.origin[i];
          }
          if(world.camera) {
            const {p,q}=world.pose(world.camera);
            if(previousCamera) {
              view.eye=add(view.eye,add(p,previousCamera.p,-1));
              if(q.some((v,i)=>Math.abs(v-previousCamera.q[i])>1e-7)) {
                view.forward=world.rotate(q,[0,0,1]);view.up=world.rotate(q,[0,1,0]);
              }
            } else {
              view.eye=add(p,scene.origin,-1);view.forward=world.rotate(q,[0,0,1]);view.up=world.rotate(q,[0,1,0]);
            }
            previousCamera={p,q};
          }
          dirty=true;
        }
      };
      playback=await BladePlayback.create(scene.runtime,hooks);
      if(playback.scriptCamera) document.getElementById("frame").title="Frame visible meshes";
      if(playback.input && (navigator.maxTouchPoints || matchMedia("(pointer:coarse)").matches))
        touchControls(playback);
    }

    function touchControls(world) {
      const pad=document.createElement("div");
      pad.style.cssText="position:fixed;inset:auto 14px max(76px,env(safe-area-inset-bottom));display:flex;"+
        "justify-content:space-between;align-items:end;pointer-events:none;user-select:none;";
      const directions=document.createElement("div"), actions=document.createElement("div");
      directions.style.cssText="display:grid;grid-template-columns:repeat(3,44px);gap:3px";
      actions.style.cssText="display:flex;gap:4px;max-width:45%;flex-wrap:wrap;justify-content:end";
      function bind(holder,id,label) {
        const button=document.createElement("button");
        button.textContent=label;
        button.style.cssText="pointer-events:auto;background:#141b26ba;width:44px;height:44px;touch-action:none;border-radius:50%";
        button.addEventListener("pointerdown",e=>{
          button.setPointerCapture(e.pointerId);world.input.press(id);button.style.background="#287e97";
        });
        button.addEventListener("lostpointercapture",()=>{world.input.release(id);button.style.background="#141b26ba";});
        holder.append(button);
        return button;
      }
      if(world.scriptCamera) {
        bind(directions,87,"↑").style.gridColumn="2";
        bind(directions,65,"←").style.gridColumn="1";
        bind(directions,83,"↓"); bind(directions,68,"→");
      }
      for(const id of world.data.code.ActionKeys) if(id!==82) bind(actions,id,String.fromCharCode(id));
      pad.append(directions,actions);document.body.append(pad);
    }

    function render() {
      const scale = Math.min(2, devicePixelRatio || 1);
      const w = Math.max(1, Math.round(canvas.clientWidth*scale));
      const h = Math.max(1, Math.round(canvas.clientHeight*scale));
      if (canvas.width !== w || canvas.height !== h) { canvas.width = w; canvas.height = h; }
      gl.viewport(0,0,w,h);
      const right = unit(cross(view.up,view.forward));
      const basis = [...right,...cross(view.forward,right),...view.forward];
      const lens = [view.halfHeight*w/h,view.halfHeight,...view.shift];
      gl.depthMask(true);
      gl.clearColor(...scene.clear);
      gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
      gl.disable(gl.BLEND);
      gl.disable(gl.CULL_FACE);
      gl.disable(gl.DEPTH_TEST);
      if (scene.sky) {
        sky.use();
        gl.uniformMatrix3fv(sky.basis,false,basis);
        gl.uniform4fv(sky.lens,lens);
        gl.uniform3fv(sky.sun,light.direction);
        gl.uniform1f(sky.intensity,scene.sky.intensity);
        for (const key of ["horizon","zenith","ground"]) gl.uniform3fv(sky[key],scene.sky[key].slice(0,3));
        gl.drawArrays(gl.TRIANGLES,0,3);
      }
      mesh.use();
      gl.uniformMatrix3fv(mesh.basis,false,basis);
      gl.uniform3fv(mesh.eye,view.eye);
      gl.uniform3f(mesh.clip,view.near,view.far,view.ortho ? 1 : 0);
      gl.uniform4fv(mesh.lens,lens);
      gl.uniform3fv(mesh.sun,light.direction);
      gl.uniform3fv(mesh.lightColor,light.color.slice(0,3).map(x => x*light.intensity/Math.PI));
      gl.uniform1f(mesh.ambient,scene.ambient);
      gl.frontFace(gl.CW);
      gl.blendFunc(gl.SRC_ALPHA,gl.ONE_MINUS_SRC_ALPHA);
      for (const draw of draws) {
        if(draw.hidden) continue;
        const geometry = meshes[draw.geometry];
        if (draw.cull) { gl.enable(gl.CULL_FACE); gl.cullFace(draw.cull === 1 ? gl.BACK : gl.FRONT); }
        else gl.disable(gl.CULL_FACE);
        if (draw.depthTest) gl.enable(gl.DEPTH_TEST); else gl.disable(gl.DEPTH_TEST);
        if (draw.blend) gl.enable(gl.BLEND); else gl.disable(gl.BLEND);
        gl.depthMask(draw.depthWrite);
        gl.uniformMatrix4fv(mesh.model,false,draw.matrix);
        gl.uniform4fv(mesh.tint,draw.color);
        gl.uniform3fv(mesh.emission,draw.emission.slice(0,3));
        gl.uniform1f(mesh.metallic,draw.metallic);
        gl.uniform1f(mesh.roughness,draw.roughness);
        gl.uniform1f(mesh.cutoff,draw.cutoff);
        gl.uniform1i(mesh.unlit,draw.unlit || draw.topology >= 2);
        gl.uniform1i(mesh.srgb,draw.srgb);
        gl.uniform1i(mesh.textured,draw.texture >= 0);
        gl.uniform4fv(mesh.uvTransform,draw.uv);
        if (draw.texture >= 0) gl.bindTexture(gl.TEXTURE_2D,textures[draw.texture]);
        gl.bindVertexArray(geometry.vao);
        if (geometry.indexed) gl.drawElements(topology[draw.topology],geometry.count,gl.UNSIGNED_INT,0);
        else gl.drawArrays(topology[draw.topology],0,geometry.count);
      }
      gl.bindVertexArray(null);
      dirty = false;
    }

    const pointers = new Map(), keys = new Set();
    function zoom(factor) {
      if (view.ortho) view.halfHeight = clamp(view.halfHeight*factor,.0001,1e8);
      else {
        const next = clamp(distance*factor,view.near*2,view.far*.95);
        view.eye = add(view.eye,view.forward,distance-next);
        distance = next;
      }
      dirty = true;
    }
    canvas.addEventListener("contextmenu", e => e.preventDefault());
    canvas.addEventListener("pointerdown", e => {
      canvas.focus();
      canvas.setPointerCapture(e.pointerId);
      pointers.set(e.pointerId,e);
    });
    for (const type of ["pointerup", "pointercancel", "lostpointercapture"])
      canvas.addEventListener(type, e => pointers.delete(e.pointerId));
    canvas.addEventListener("pointermove", e => {
      if(playback?.scriptCamera && ((e.buttons & 2) || e.pointerType==="touch")) return;
      const prev = pointers.get(e.pointerId);
      if (!prev) return;
      pointers.set(e.pointerId,e);
      if (pointers.size > 1) {
        const other = [...pointers.values()].find(p => p !== e);
        const gap = p => Math.hypot(p.clientX-other.clientX,p.clientY-other.clientY);
        if (gap(prev)>2 && gap(e)>2) zoom(gap(prev)/gap(e));
        return;
      }
      const f = view.forward;
      const yaw = Math.atan2(f[0],f[2]) + (e.clientX-prev.clientX)*.005;
      const pitch = clamp(Math.asin(clamp(f[1],-1,1)) - (e.clientY-prev.clientY)*.005,-1.56,1.56);
      const forward = [Math.sin(yaw)*Math.cos(pitch),Math.sin(pitch),Math.cos(yaw)*Math.cos(pitch)];
      if (!(e.buttons & 2)) view.eye = add(view.eye,add(f,forward,-1),distance);
      view.forward = forward;
      view.up = [0,1,0];
      dirty = true;
    });
    canvas.addEventListener("wheel", e => {
      e.preventDefault();
      zoom(Math.exp(clamp(e.deltaY*(e.deltaMode ? .04 : .0015),-1,1)));
    }, { passive:false });
    window.addEventListener("keydown", e => {
      if (e.ctrlKey || e.altKey || e.metaKey || e.target.tagName === "SELECT") return;
      keys.add(e.code);
      if (e.code === "KeyR") { reset();previousCamera=null; }
      if (e.code === "KeyF" && !playback?.scriptCamera) frame();
    });
    window.addEventListener("keyup", e => keys.delete(e.code));
    window.addEventListener("blur", () => { keys.clear(); pointers.clear(); });
    window.addEventListener("resize", () => { dirty = true; });
    document.getElementById("frame").onclick = frame;
    document.getElementById("reset").onclick = () => {
      if(playback?.data.code?.ActionKeys.includes(82)) { playback.input.press(82);playback.input.release(82); }
      reset();previousCamera=null;
    };
    const fullscreen = document.getElementById("fullscreen");
    fullscreen.hidden = !document.fullscreenEnabled;
    fullscreen.onclick = () => document.fullscreenElement ? document.exitFullscreen() : document.documentElement.requestFullscreen();
    document.addEventListener("fullscreenchange", () => {
      fullscreen.textContent = document.fullscreenElement ? "Exit" : "Fullscreen";
    });
    canvas.title = "Drag to orbit · Right drag to look · Scroll to zoom · WASD to move · Q/E down/up";
    canvas.addEventListener("webglcontextlost", e => {
      e.preventDefault();
      status.textContent = "Graphics context lost. Waiting for recovery…";
    });
    canvas.addEventListener("webglcontextrestored", () => location.reload());
    let last = performance.now();
    function tick(now) {
      if(playback) {
        try { playback.advance((now-last)/1000); }
        catch(error) { fail(error);return; }
      }
      const speed = Math.min(.05,(now-last)/1000)*clamp(radius*.45,1,18)*(keys.has("ShiftLeft") ? 3 : 1);
      last = now;
      const axis = (pos,neg) => Number(keys.has("Key"+pos))-Number(keys.has("Key"+neg));
      const x = axis("D","A"), z = axis("W","S"), y = axis("E","Q");
      if (!playback?.scriptCamera && (x || y || z)) {
        const right = unit(cross(view.up,view.forward));
        view.eye = add(add(add(view.eye,right,x*speed),view.forward,z*speed),[0,1,0],y*speed);
        dirty = true;
      }
      if (dirty && !gl.isContextLost()) render();
      requestAnimationFrame(tick);
    }
    render();
    status.textContent = draws.length ? "" : "No visible meshes in this scene.";
    requestAnimationFrame(tick);
  }

  try {
    if (!gl) throw Error("WebGL 2 is unavailable. Enable hardware acceleration or try another browser.");
    const payload = document.getElementById("blade-scene");
    const scene = payload.dataset.key ? bladeReadPayload(payload) : JSON.parse(payload.textContent);
    payload.remove();
    Promise.resolve(scene).then(start).catch(fail);
  } catch (error) { fail(error); }
  function fail(error) {
    status.textContent = "Web Player: " + error.message;
    console.error(error);
  }
})();
