import test from 'node:test'
import assert from 'node:assert/strict'
import { appendJobs, compile, copy, defaultFarmLoop, fromJob, insert, readWorkflow, row, valid, workflowFile } from '../src/workflowPlan.ts'
import { availableJobs, parseQueue } from '../src/queueMemory.ts'

const plan = (...rows) => ({ name: 'test', id: 'plan', rows })
const check = (...rows) => valid({ plans: [plan(...rows)], selected: 'plan' })

test('power stays last, cannot be nested or duplicated, and copies are disarmed', () => {
  const power = row('shutdown')
  assert.equal(power.enabled, false)
  power.enabled = true
  const group = row('loop')
  const list = insert([power], group)
  assert.deepEqual(insert(list, power), [group, power])
  assert.deepEqual(insert(list, power, group.id), list)
  assert.equal(copy(power).enabled, false)
  assert.equal(check(power, group), false)
  assert.throws(() => compile(plan(power), [], ''), /wf.powerOnly/)
})
test('empty loops and groups without selected children are skipped without changing the plan', () => {
  const group = row('loop')
  group.body = [row('wait')]
  assert.ok(check(group, copy(group)))
  assert.equal(check(group, group), false)
  assert.equal(check({ ...group, body: [copy(group)] }), false)
  group.body[0].enabled = false
  const empty = { ...row('loop'), gap: 3600 }
  const original = plan(empty, row('daily'), group, row('mail'))
  const { jobs, workflow } = compile(original, [], '')
  assert.deepEqual(jobs.map(j => j.category), ['daily', 'mail'])
  assert.deepEqual(workflow.groups.map(g => g.steps[0].id), [original.rows[1].id, original.rows[3].id])
  assert.equal(original.rows.length, 4)
  assert.throws(() => compile(plan(group, empty), [], ''), /wf.noTasks/)
  assert.throws(() => compile(plan(empty, { ...row('shutdown'), enabled: true }), [], ''), /wf.powerOnly/)
})
test('patrol keeps original route order and does not expand repeats into the job array', () => {
  const group = row('loop')
  group.repeats = 999
  group.body = [{ ...row('patrol'), repeats: 99, gap: 20, skip: true, rounds: 3 }, row('wait')]
  const source = ['b','a'].map(routeId => ({ routeId, plugin: 'patrol', rounds: 1, resume: true, category: 'daily' }))
  const { jobs, workflow } = compile(plan(group, { ...row('daily'), enabled: false }, row('mail')), source, '05:30')
  assert.deepEqual(jobs.slice(0, 2), source.map(j => ({ ...j, rounds: 3 })))
  assert.equal(jobs.length, 3)
  assert.equal(jobs[2].category, 'mail')
  assert.equal(workflow.clock, '05:30')
  assert.equal(workflow.groups[0].rounds, 999)
  assert.deepEqual(workflow.groups[0].steps.map(s => s.count), [2, 0])
  assert.equal(workflow.groups[0].steps[0].skip, true)
  assert.equal(workflow.groups[0].steps[0].gap, 20)
  assert.throws(() => compile(plan(row('patrol')), [], ''), /wf.noRoute/)
})
test('home tasks preserve recipe order and hatch scan', () => {
  const { jobs } = compile(plan({ ...row('mill'), recipes: [5, 1], high: true }, { ...row('hatch'), rescan: true }), [], '')
  assert.deepEqual(jobs[0].recipes, [5, 1])
  assert.equal(jobs[0].preferHighQuality, true)
  assert.equal(jobs[1].rescan, true)
})

test('a farm task names the lines of its batch and survives the saved queue', () => {
  assert.throws(() => compile(plan(row('farm')), [], ''), /wf.noFarmLines/)
  const farm = { lines: [{ id: 'line-2', name: 'L2', mapId: 'sprout-valley', mapVersion: '1', revision: 'r', source: 'local',
    pointCount: 3, flight: true, previewOnly: false, manualStart: false, purpose: 'farm' }], loop: defaultFarmLoop }
  const jobs = compile(plan(row('farm')), [], '', [], farm).jobs
  assert.deepEqual(jobs, [{ plugin: 'farm', routeId: '', lines: ['line-2'], rounds: 1, resume: false, category: 'daily' }])
  assert.equal(fromJob(jobs[0]).kind, 'farm')
  assert.equal(fromJob(jobs[0]).loopSource, 'task')
  assert.deepEqual(parseQueue(JSON.stringify(jobs)).jobs, jobs)
  assert.deepEqual(availableJobs(jobs, [{ id: 'line-2', previewOnly: true }]), [])
  assert.deepEqual(availableJobs(jobs, [{ id: 'line-2', previewOnly: false }]), jobs)
})

test('a loop counts its interval from the end of its round; a task that loops on its own keeps that inside the task', () => {
  const group = compile(plan({ ...row('loop'), gap: 600, body: [row('daily')] }), [], '').workflow.groups[0]
  assert.equal(group.gap, 600)
  assert.equal('fromFirst' in group, false)
  // A farm row inside a loop brings its own loop along. The loop around it keeps the rule of every loop.
  const farm = { lines: [
    { id: 'line-1', name: 'L1', mapId: 'sprout-valley', mapVersion: '1', revision: 'r', source: 'local', pointCount: 3,
      flight: true, previewOnly: false, manualStart: false, purpose: 'farm' },
    { id: 'line-2', name: 'L2', mapId: 'sprout-valley', mapVersion: '1', revision: 'r', source: 'local', pointCount: 3,
      flight: true, previewOnly: false, manualStart: false, purpose: 'farm' }], loop: { rounds: 3, multi: true, cooldownMin: 10 } }
  const own = compile(plan({ ...row('loop'), gap: 600, body: [row('farm')] }), [], '', [], farm)
  assert.deepEqual(own.jobs.map(job => [job.lines, job.rounds, job.intervalSec]), [[['line-1', 'line-2'], 3, 600]])
  assert.deepEqual(own.workflow.groups[0], { rounds: 2, gap: 600, steps: [{ id: own.workflow.groups[0].steps[0].id, count: 1, repeats: 1, gap: 0, skip: false, confirm: false, seconds: 0 }] })
  const theirs = compile(plan({ ...row('loop'), body: [{ ...row('farm'), loopSource: 'workflow' }] }), [], '', [], farm)
  assert.deepEqual(theirs.jobs.map(job => [job.lines, job.rounds, job.intervalSec]), [[['line-1', 'line-2'], 1, undefined]])
})

test('a plan saved with the removed cooldown field still loads and the field is dropped', () => {
  const saved = { ...row('loop'), cooldown: 600, body: [row('daily')] }
  assert.ok(check(saved))
  const group = compile(plan(saved), [], '').workflow.groups[0]
  assert.equal('cooldown' in group, false)
})

test('import preserves job options and inserts before shutdown only in the selected plan', () => {
  const first = plan(row('wait'))
  const selected = { ...plan(row('shutdown')), id: 'selected' }
  const jobs = [
    { plugin: 'patrol', routeId: 'a', resume: true, rounds: 4, category: 'daily' },
    { plugin: 'rewards', routeId: '', resume: false, rounds: 3, category: 'mail' },
    { plugin: 'mill', routeId: '', resume: false, rounds: 1, category: 'daily', recipes: [2, 0],
      recipe: 2, quantity: 3, preferHighQuality: true },
    { plugin: 'hatch', routeId: '', resume: false, rounds: 1, category: 'daily', rescan: true },
  ]
  const data = appendJobs({ plans: [first, selected], selected: selected.id }, jobs)
  assert.ok(valid(data))
  assert.equal(data.plans[0], first)
  assert.equal(data.plans[1].rows.at(-1).kind, 'shutdown')
  assert.deepEqual(compile(data.plans[1], [], '').jobs, jobs)
  const extra = appendJobs(data, [{ ...jobs[3], loop: true }])
  assert.equal(extra.plans[1].rows.at(-2).enabled, false)
})

test('shared workflows preserve settings, isolate IDs and require shutdown opt-in', () => {
  const task = { ...row('patrol'), route: 'route-7', map: 'area', skip: true, gap: 20, repeats: 3, confirm: true }
  const group = { ...row('loop'), body: [task, { ...row('wait'), enabled: false }] }
  const original = plan(row('loop'), group, { ...row('shutdown'), enabled: true })
  const file = JSON.stringify(workflowFile(original, '08:15'))
  const result = readWorkflow(file, [original])
  assert.equal(result.plan.name, 'test (2)')
  assert.equal(result.clock, '08:15')
  assert.equal(result.disarmed, true)
  assert.equal(result.plan.rows.at(-1).enabled, false)
  assert.equal(result.plan.rows[1].body[1].enabled, false)
  assert.notEqual(result.plan.rows[1].body[0].id, task.id)
  assert.deepEqual({ ...result.plan.rows[1].body[0], id: task.id }, task)
  assert.ok(valid({ plans: [original, result.plan], selected: result.plan.id }))
  const { jobs, workflow } = compile(result.plan, [], result.clock)
  assert.equal(jobs.length, 1)
  assert.equal(workflow.groups.length, 1)
  assert.equal(workflow.shutdown, 0)
})
test('reject malformed, incompatible and nested workflow files', () => {
  const file = workflowFile(plan(row('daily')), '')
  for (const bad of [null, {}, { ...file, version: 2 }, { ...file, clock: '24:00' },
    workflowFile(plan({ ...row('wait'), seconds: -1 }), ''),
    workflowFile(plan({ ...row('loop'), body: [row('loop')] }), '')]) {
    assert.throws(() => readWorkflow(JSON.stringify(bad), []), /wf.badFile/)
  }
  assert.throws(() => readWorkflow('{', []), /wf.badFile/)
})
