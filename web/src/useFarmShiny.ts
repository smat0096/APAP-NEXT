import { useEffect, useMemo, useState } from 'react'
import type { Home, Job, Summary } from './model'
import { farmJobs, farmShinyLoopKey, farmShinyRoutesKey, readChecked, readFarmLoop, type FarmLoop, type LoopSource } from './workflowPlan'
import { routesFor } from './routes'

// The page of the farm batch keeps its own state. Checked lines and the loop live in the browser beside the patrol page's,
// under keys of their own, so neither page changes the other.
export function useFarmShiny(home?: Home) {
  const [ids, setIds] = useState(() => readChecked(localStorage.getItem(farmShinyRoutesKey)))
  const [loop, setLoop] = useState<FarmLoop>(() => readFarmLoop(localStorage.getItem(farmShinyLoopKey)))
  useEffect(() => {
    try { localStorage.setItem(farmShinyRoutesKey, JSON.stringify(ids)) } catch { /* Keep the in-memory choice. */ }
  }, [ids])
  useEffect(() => {
    try { localStorage.setItem(farmShinyLoopKey, JSON.stringify(loop)) } catch { /* Keep the in-memory choice. */ }
  }, [loop])
  const routes = useMemo(() => routesFor(home?.routes, 'farm_shiny'), [home?.routes])
  const byId = useMemo(() => new Map(routes.map(item => [item.id, item])), [routes])
  // A checked line that is missing for now stays checked in memory and comes back when it returns.
  const checked = useMemo(() => ids.map(id => byId.get(id)).filter((item): item is Summary => !!item), [ids, byId])
  return {
    routes,
    checked,
    toggle(id: string) { setIds(list => list.includes(id) ? list.filter(v => v !== id) : [...list, id]) },
    loop,
    setLoop,
    jobs(mapId?: string, source: LoopSource = 'task'): Job[] { return farmJobs(checked, loop, mapId, source) },
  }
}

export type FarmShiny = ReturnType<typeof useFarmShiny>
