import test from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync,readdirSync} from 'node:fs';
import {createHash} from 'node:crypto';
import {validate,recommend} from '../.ai/core/route.mjs';
import {evaluate,skills,run} from '../.ai/core/control.mjs';

const read = file=>readFileSync(new URL('../.ai/'+file,import.meta.url),'utf8').replaceAll('\r\n','\n');
const project=JSON.parse(read('project.json'));

test('framework code matches the pinned upstream snapshot',()=>{
 const {hashes}=JSON.parse(read('framework.lock.json'));
 assert.deepEqual(readdirSync(new URL('../.ai/core/',import.meta.url)).sort(),Object.keys(hashes).sort());
 for(const [file,expected] of Object.entries(hashes))
  assert.equal(createHash('sha256').update(read('core/'+file)).digest('hex'),expected,file);
});
test('all enterprise specialists and procedures load with legacy implementer',()=>{
 const {roles}=validate(project);
 assert.equal(Object.keys(roles).length,48);
 assert.equal(Object.keys(skills(project)).length,26);
 assert.deepEqual(evaluate(project).failures,[]);
 assert.deepEqual(run(project,'doctor',[],new URL('../',import.meta.url).pathname).missingSources,[]);
});
test('review does not authorize implementation and privacy checks accumulate',()=>{
 for(const host of ['codex','claude','github-copilot']){
  const result=recommend(project,host,'cli','review consent handling',['RefTestManagement.Ui/src/page.ts']);
  assert.equal(result.owner,'code-reviewer');
  assert.equal(result.access,'read-only');
  assert.equal(result.minimum,4);
  assert.ok(result.reviewers.includes('privacy-reviewer'));
  assert.ok(result.reviewers.includes('accessibility-specialist'));
  assert.equal(result.model,null);
 }
});
