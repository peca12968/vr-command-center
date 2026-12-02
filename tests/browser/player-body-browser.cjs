const fs=require('node:fs/promises'),path=require('node:path');
module.exports=async function({context,tokens,base,root,screenshots,check}){
 const page=await context.newPage(),errors=[];page.on('pageerror',e=>errors.push(e.message));
 const {playerFireFixture}=await import('./player-fire-fixture.mjs'),{playerBodyPose}=await import('../../src/VrCommand.Api/wwwroot/console/player-body.js');
 const sample=JSON.parse(await fs.readFile(path.join(root,'src/VrCommand.Api/wwwroot/console/examples/simulation.json'),'utf8')),d=playerFireFixture(sample);d.assetSet='player-body-v1';d.playerPresentationVersion=1;
 for(const f of d.frames)for(const p of f.players){p.hasPlayerPresentation=true;p.walking=f.phase!=='Preparing'&&p.health>0&&p.connected;}
 const load=async data=>{await page.locator('#replay-file').setInputFiles({name:'player-body.json',mimeType:'application/json',buffer:Buffer.from(JSON.stringify(data))});await page.waitForFunction(set=>document.querySelector('#replay-canvas').dataset.assetSet===set,data.assetSet);};
 try{await page.goto(base+'/console/');await page.locator('#login-key').fill(tokens.Master);await page.locator('#login-form button').click();await page.locator('#tab-replay').click();await load(d);
  check(Number(await page.locator('#replay-canvas').getAttribute('data-player-body-triangles'))>300&&await page.locator('#replay-canvas').getAttribute('data-rifle-triangles')==='264','Player replay renders the new military head, vest, legs and arms while preserving the original rifle');
  await load({ ...d, assetSet: 'field-props-v2' });
  const canvas = page.locator('#replay-canvas');
  check(await canvas.getAttribute('data-prop-triangles') === '370' && Number(await canvas.getAttribute('data-player-body-triangles')) > 300,
    'Refined recording loads the pressed-steel drum with the retained player body');
  await load(d);
  check(await canvas.getAttribute('data-prop-triangles') === '386', 'Loading the earlier recording restores the original drum');
  const i=d.frames.findIndex(f=>f.players.some(p=>p.walking)&&f.tick%12===3);if(i<0)throw Error('Fixture lacks nonzero player gait');await page.locator('#replay-timeline').fill(String(i));
  const rows=()=>page.locator('#replay-canvas').getAttribute('data-player-body-poses').then(JSON.parse),first=await rows(),p=d.frames[i].players[0],pose=playerBodyPose(p,d.frames[i].tick),row=first.find(v=>v.id===p.id);
  check(row&&Math.abs(row.stride-pose.stride)<.00001&&row.arms&&row.head.every((v,k)=>Math.abs(v-[p.head.x,p.head.y,p.head.z][k])<.00001)&&row.rightWrist.every((v,k)=>Math.abs(v-pose.right.wrist[k])<.00001),'Rendered player head and adaptive glove wrist match the saved rig and accepted gait clock');
  await page.locator('#replay-timeline').focus();await page.locator('#replay-timeline').press('End');await page.locator('#replay-timeline').fill(String(i));check(JSON.stringify(await rows())===JSON.stringify(first),'Direct player replay seeks restore identical body, wrist and gait transforms');
  await page.screenshot({path:path.join(screenshots,'player-body-replay.png'),fullPage:true});
  const tracked=structuredClone(d);for(const f of tracked.frames)for(const p of f.players)if(p.rig.kind!=='None')p.rig.kind='Tracked';await page.locator('#replay-file').setInputFiles({name:'tracked-shape.json',mimeType:'application/json',buffer:Buffer.from(JSON.stringify(tracked))});await page.waitForFunction(()=>JSON.parse(document.querySelector('#replay-canvas').dataset.playerBodyPoses||'[]').every(p=>!p.arms));check((await rows()).every(p=>!p.arms),'Tracked fixture keeps its real joint markers and hides synthetic glove arms without claiming headset evidence');
  await load(playerFireFixture(sample));check(await page.locator('#replay-canvas').getAttribute('data-player-body-triangles')==='0'&&errors.length===0,'Retained player-fire recordings keep old player shapes and release new body resources without page errors');
  const batchEvidence = await page.evaluate(async recording => {
    const { ReplayScene } = await import('/console/replay-scene.js');
    const { validateRecording } = await import('/console/replay-model.js');
    const container = document.createElement('div');
    container.style.cssText = 'position:fixed;left:0;top:0;width:800px;height:450px;pointer-events:none';
    const canvas = document.createElement('canvas');
    container.append(canvas);
    document.body.append(container);
    const scene = new ReplayScene(canvas, () => {}, () => {});
    try {
      const roomIds = [1, 2, 3, 4, 5];
      const props = roomIds.flatMap(roomId => Array.from({ length: 500 }, (_, index) => ({
        id: crypto.randomUUID(), roomId, kind: index % 2 ? 'Barrel' : 'Sandbag',
        feet: { x: (roomId - 3) * 14 + (index % 25 - 12) * .4, y: 0, z: (Math.floor(index / 25) - 10) * .5 },
        yaw: index % 360,
      })));
      const replacement = props.findLastIndex(p => p.roomId === recording.props[0].roomId && p.kind === recording.props[0].kind);
      props[replacement] = recording.props[0];
      const refined = { ...recording, assetSet: 'field-props-v2', roomIds, props };
      validateRecording(refined);
      scene.load(refined);
      const batchMeshes = scene.stage.children.filter(mesh => mesh.isInstancedMesh);
      const instanceCount = batchMeshes.reduce((total, mesh) => total + mesh.count, 0);
      const drawn = [];
      let releasedBatches = 0, releasedAtlas = 0;
      for (const mesh of batchMeshes) {
        mesh.onBeforeRender = () => drawn.push(mesh.name);
        mesh.addEventListener('dispose', () => releasedBatches++);
      }
      batchMeshes[0].material.map.addEventListener('dispose', () => releasedAtlas++);
      const matrix = batchMeshes.find(mesh => mesh.name === 'Room 5 / Barrel').instanceMatrix.array.slice(16, 32);
      scene.restoreView({ target: [0, .8, 0], theta: 0, phi: .08, radius: 72 });
      const all = drawn.splice(0);
      scene.preset('top', 5);
      const focused = drawn.splice(0);
      scene.load(recording);
      const legacyTriangles = Number(canvas.dataset.propTriangles);
      const legacyBatches = scene.stage.children.filter(mesh => mesh.isInstancedMesh).length;
      scene.reset();
      return { instanceCount, all, focused, matrix: [...matrix], releasedBatches, releasedAtlas, legacyTriangles, legacyBatches };
    } finally {
      scene.observer.disconnect();
      scene.renderer.dispose();
      container.remove();
    }
  }, d);
  await fs.writeFile(path.join(screenshots, 'spectator-prop-batches.json'), JSON.stringify(batchEvidence, null, 2));
  check(batchEvidence.instanceCount === 2500 && batchEvidence.all.length === 10 && new Set(batchEvidence.all).size === 10,
    'The five-room overview submits 2,500 props in 10 room/material batches');
  check(batchEvidence.focused.length < 10 && batchEvidence.focused.includes('Room 5 / Sandbag') && batchEvidence.focused.includes('Room 5 / Barrel'),
    'Focusing on room five keeps both meshes and culls out-of-view room batches');
  const yaw = 3 * Math.PI / 180;
  const expected = [Math.cos(yaw), 0, -Math.sin(yaw), 0, 0, 1, 0, 0, Math.sin(yaw), 0, Math.cos(yaw), 0, 24.4, 0, -5, 1];
  check(batchEvidence.matrix.every((value, index) => Math.abs(value - expected[index]) < .00001),
    'Instanced scenery retains the saved metre position and yaw');
  check(batchEvidence.releasedBatches === 10 && batchEvidence.releasedAtlas === 1 && batchEvidence.legacyTriangles === 386 && batchEvidence.legacyBatches === 1,
    'Reloading an earlier replay releases instance buffers and the refined atlas and restores the earlier drum');
 }catch(e){await page.screenshot({path:path.join(screenshots,'player-body-failure.png'),fullPage:true}).catch(()=>{});throw e;}finally{await page.close();}
};
