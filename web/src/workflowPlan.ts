import type { Job, Snapshot, Summary } from './model'

// Where a sub-task takes its loop from: its own settings, or the workflow's.
export type LoopSource = 'task' | 'workflow'
// The farm page keeps its own lines and its own loop. Neither is shared with the patrol page.
export type FarmLoop = { rounds: number; multi: boolean; cooldownMin: number }
/** Where a sub-task takes its loop from: its own settings, or the workflow's. */
export const farmRoutesKey = 'farm.routes.v1'
export const farmLoopKey = 'farm.loop.v1'
export const defaultFarmLoop: FarmLoop = { rounds: 1, multi: false, cooldownMin: 10 }
export const farmLoopLimits = {
  rounds: { min: 1, max: 999 },
  cooldownMin: { min: 0.5, max: 1440 },
}

export function readChecked(text: string | null): string[] {
  try {
    const ids: unknown = JSON.parse(text || '[]')
    return Array.isArray(ids) && ids.every(id => typeof id === 'string') ? [...new Set(ids)] : []
  } catch { return [] }
}

export function readFarmLoop(text: string | null): FarmLoop {
  try {
    const raw = JSON.parse(text || 'null')
    const { rounds, multi, cooldownMin } = { ...defaultFarmLoop, ...(raw && typeof raw === 'object' ? raw : {}) }
    return {
      rounds: Number.isInteger(rounds) && rounds >= farmLoopLimits.rounds.min && rounds <= farmLoopLimits.rounds.max
        ? rounds : defaultFarmLoop.rounds,
      multi: typeof multi === 'boolean' ? multi : defaultFarmLoop.multi,
      cooldownMin: typeof cooldownMin === 'number' && cooldownMin >= farmLoopLimits.cooldownMin.min &&
        cooldownMin <= farmLoopLimits.cooldownMin.max ? cooldownMin : defaultFarmLoop.cooldownMin,
    }
  } catch { return { ...defaultFarmLoop } }
}

/**
 * The loop a farm task runs with. On its own settings it is the rounds of the farm page, and the refresh
 * cooldown between rounds when the lines are looped across. On the workflow's settings the task has no
 * loop of its own: one round, and the workflow repeats it.
 */
export function farmJobLoop(loop: FarmLoop, source: LoopSource): { rounds: number; intervalSec: number } {
  if (source === 'workflow') return { rounds: 1, intervalSec: 0 }
  return { rounds: loop.rounds, intervalSec: loop.multi ? Math.round(loop.cooldownMin * 60) : 0 }
}

/** The farm task: the checked lines, one batch for each map that has checked lines. */
export function farmJobs(lines: Summary[], loop: FarmLoop, mapId?: string, source: LoopSource = 'task'): Job[] {
  const byMap = new Map<string, string[]>()
  for (const line of lines)
    if (!line.previewOnly && (!mapId || line.mapId === mapId)) byMap.set(line.mapId, [...(byMap.get(line.mapId) ?? []), line.id])
  const { rounds, intervalSec } = farmJobLoop(loop, source)
  const jobs: Job[] = []
  for (const [, named] of byMap) {
    const job: Job = { plugin: 'farm', routeId: '', lines: named, rounds, resume: false, category: 'daily' }
    jobs.push(intervalSec > 0 ? { ...job, intervalSec } : job)
  }
  return jobs
}

export const kinds = ['patrol', 'farm', 'loop', 'wait', 'daily', 'mail', 'mill', 'hatch', 'shutdown'] as const
export type Kind = typeof kinds[number]
export type Row = {
  id: string; kind: Kind; enabled: boolean; repeats: number; gap: number; skip: boolean
  seconds: number; map?: string; route: string; rounds: number; confirm: boolean; resume: boolean; body: Row[]
  recipes: number[]; high: boolean; quantity: number; rescan: boolean
  /** Only for a sub-task that has a loop of its own. Where its loop comes from; its own by default. */
  loopSource?: LoopSource
}
export type Plan = { id: string; name: string; rows: Row[] }
export type Library = { plans: Plan[]; selected: string }
type Step = Pick<Row, 'id' | 'repeats' | 'gap' | 'skip' | 'seconds' | 'confirm'> & { count: number }
export type Schedule = { plan: string; name: string; clock: string; shutdown: number;
  groups: { rounds: number; gap: number; steps: Step[] }[] }
export type FlowProgress = {
  id: string; plan: string; name: string; started: string; step: string; round: number; repeat: number
  done: number; total: number; skipped: number; left: number; phase: string
}
export type RecordLine = Pick<Snapshot, 'state' | 'status'> & FlowProgress
export function row(kind: Kind): Row {
  return { id: crypto.randomUUID(), kind, enabled: kind !== 'shutdown', repeats: kind === 'loop' ? 2 : 1,
    gap: 0, skip: false, seconds: kind === 'shutdown' ? 30 : 10, route: '', rounds: ['mill', 'hatch', 'daily', 'mail'].includes(kind) ? 1 : 0, confirm: false,
    resume: false, body: [], recipes: [1, 2, 3, 4, 5, 6], high: false, quantity: 0, rescan: false }
}
export function copy(r: Row): Row {
  return { ...r, id: crypto.randomUUID(), body: r.body.map(copy), enabled: r.enabled && r.kind !== 'shutdown' }
}
export function valid(data: Library): boolean {
  const ids = new Set<string>()
  function unique(id: string) {
    if (!id || typeof id !== 'string' || ids.has(id)) return false
    ids.add(id)
    return true
  }
  function range(n: number, min: number, max: number) {
    return Number.isInteger(n) && n >= min && n <= max
  }
  function rows(list: Row[], child: boolean): boolean {
    return Array.isArray(list) && list.every((r, i) => r && unique(r.id) && kinds.includes(r.kind) &&
      [r.enabled, r.skip, r.confirm, r.resume, r.high, r.rescan].every(v => typeof v === 'boolean') &&
      (r.map === undefined || typeof r.map === 'string') &&
      (r.loopSource === undefined || r.loopSource === 'task' || r.loopSource === 'workflow') && typeof r.route === 'string' && range(r.repeats, 1, r.kind === 'loop' ? 999 : 99) &&
      range(r.gap, 0, 3600) && range(r.rounds, 0, 999) && range(r.quantity, 0, 99) &&
      Array.isArray(r.recipes) && r.recipes.length > 0 && r.recipes.every(n => range(n, 0, 6)) &&
      new Set(r.recipes).size === r.recipes.length && range(r.seconds, 1, 86400) &&
      (r.kind !== 'shutdown' || (!child && i === list.length - 1 && range(r.seconds, 15, 300))) &&
      (r.kind === 'loop' ? !child && rows(r.body, true) : Array.isArray(r.body) && !r.body.length))
  }
  return Array.isArray(data?.plans) && data.plans.every(p => p && unique(p.id) && typeof p.name === 'string' && p.name.trim() && rows(p.rows, false))
    && data.plans.some(p => p.id === data.selected)
}
export function insert(list: Row[], item: Row, target = ''): Row[] {
  if (target) return list.map(s => s.id === target && s.kind === 'loop' && !['shutdown','loop'].includes(item.kind)
    ? { ...s, body: [...s.body, item] } : s)
  if (list.at(-1)?.kind !== 'shutdown') return [...list, item]
  return item.kind === 'shutdown' ? list : [...list.slice(0, -1), item, ...list.slice(-1)]
}
export function runnable(r: Row) {
  return r.enabled && (r.kind !== 'loop' || r.body.some(child => child.enabled))
}
export function compile(plan: Plan, patrol: Job[], clock: string, routes: Summary[] = [],
  farm?: { lines: Summary[]; loop: FarmLoop }) {
  const jobs: Job[] = []
  const workflow: Schedule = { plan: plan.id, name: plan.name, clock, shutdown: 0, groups: [] }
  function step(r: Row): Step {
    const first = jobs.length
    const base: Job = { plugin: 'rewards', routeId: '', category: 'daily', rounds: r.rounds || 1, resume: false }
    switch (r.kind) {
      case 'patrol': {
        const list: Job[] = r.route ? [{ ...base, plugin: 'patrol', routeId: r.route, resume: r.resume }]
          : patrol.filter(j => !r.map || routes.some(s => s.id === j.routeId && s.mapId === r.map))
        if (!list.length) throw new Error('wf.noRoute')
        jobs.push(...list.map(j => ({ ...j, rounds: r.rounds || j.rounds })))
        break
      }
      case 'farm':
        // The farm task is what the farm page has checked. It loops on its own settings unless the row
        // says the workflow's loop is used, in which case it runs one round here and the workflow repeats it.
        try { jobs.push(...farmJobs(farm?.lines ?? [], farm?.loop ?? defaultFarmLoop, r.map, r.loopSource ?? 'task')) }
        catch { throw new Error('error.job') }
        if (!jobs.length || jobs.length === first) throw new Error('wf.noFarmLines')
        break
      case 'mail': case 'daily': jobs.push({ ...base, category: r.kind }); break
      case 'mill': jobs.push({ ...base, plugin: 'mill', recipe: r.recipes[0], recipes: r.recipes,
        quantity: r.quantity, preferHighQuality: r.high }); break
      case 'hatch': jobs.push({ ...base, plugin: 'hatch', rescan: r.rescan }); break
      case 'wait': break
      default: throw new Error('error.job')
    }
    return { id: r.id, count: jobs.length - first, repeats: r.repeats, gap: r.gap, skip: r.skip,
      confirm: r.kind === 'patrol' && r.confirm, seconds: r.kind === 'wait' ? r.seconds : 0 }
  }
  for (const r of plan.rows.filter(runnable)) {
    if (r.kind === 'shutdown') { workflow.shutdown = r.seconds; continue }
    const loop = r.kind === 'loop'
    const steps = loop ? r.body.filter(c => c.enabled).map(step) : [step(r)]
    workflow.groups.push({ rounds: loop ? r.repeats : 1, gap: loop ? r.gap : 0, steps })
  }
  if (!workflow.groups.length) throw new Error(workflow.shutdown ? 'wf.powerOnly' : 'wf.noTasks')
  return { jobs, workflow }
}

export function fromJob(job: Job): Row {
  const kind = job.plugin === 'rewards' ? job.category : job.plugin
  const item = row(kind)
  return { ...item, enabled: !job.loop, route: job.routeId || '', rounds: job.rounds, resume: job.resume,
    recipes: job.recipes ?? (job.recipe == null ? item.recipes : [job.recipe]),
    high: !!job.preferHighQuality, quantity: job.quantity ?? 0, rescan: !!job.rescan, loopSource: job.plugin === 'farm' ? 'task' : undefined }
}

export function appendJobs(data: Library, jobs: Job[]): Library {
  return { ...data, plans: data.plans.map(plan => plan.id !== data.selected ? plan : {
    ...plan, rows: jobs.reduce((rows, job) => insert(rows, fromJob(job)), plan.rows)
  }) }
}

export type WorkflowFile = { format: 'apap-next.workflow'; version: 1; plan: Plan; clock: string }
export const maxWorkflowBytes = 2 * 1024 * 1024
export function workflowFile(plan: Plan, clock: string): WorkflowFile {
  return { format: 'apap-next.workflow', version: 1, plan, clock }
}

export function readWorkflow(text: string, plans: Plan[]) {
  let file: WorkflowFile
  try { file = JSON.parse(text) }
  catch { throw new Error('wf.badFile') }
  if (file?.format !== 'apap-next.workflow' || file.version !== 1 ||
      typeof file.clock !== 'string' || (file.clock && !/^([01]\d|2[0-3]):[0-5]\d$/.test(file.clock)) ||
      !file.plan || !valid({ plans: [file.plan], selected: file.plan.id })) throw new Error('wf.badFile')
  const source = file.plan
  const fields = new Set([...Object.keys(row('wait')), 'map', 'loopSource'])
  const all = source.rows.flatMap(r => [r, ...r.body])
  if (all.some(r => Object.keys(r).some(key => !fields.has(key)))) throw new Error('wf.badFile')
  const base = source.name.trim()
  let name = base
  for (let i = 2; plans.some(p => p.name === name); i++) name = base + ' (' + i + ')'
  return {
    plan: { id: crypto.randomUUID(), name, rows: source.rows.map(copy) },
    clock: file.clock,
    disarmed: source.rows.some(r => r.kind === 'shutdown' && r.enabled),
  }
}
