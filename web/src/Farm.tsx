import { Swords } from 'lucide-react'
import { useActive, useSnapshot } from './bridge'
import { FarmRecords, useFoundEvents } from './FarmRecords'
import { farmLoopLimits } from './workflowPlan'
import { StateTag } from './Jobs'
import { mapName, t } from './text'
import { Blank, Field, Numeric, Switch, validNumber, useAction } from './ui'
import { useWorkspace } from './workspace'
import './farm.css'

// The farm page: its own lines, its own loop, and the records of the special kibo its lines found.
export default function Farm() {
  const { home, farm, start, starting } = useWorkspace()
  const active = useActive()
  const snapshot = useSnapshot()
  const { busy, run } = useAction()
  const records = useFoundEvents()
  const held = new Set(records.events.filter(event => !event.state).map(event => event.line))
  const lines = farm.routes
  const maps = (home?.atlases ?? []).filter(atlas => lines.some(line => line.mapId === atlas.id))
  const nameOf = (id: string) => lines.find(line => line.id === id)?.name
  return <div className="farm-page">
    <section className="farm-card">
      <div className="caption"><h2>{t('farm.lines')}</h2><span>{t('farm.checkedCount', { n: farm.checked.length })}</span></div>
      {maps.length === 0 ? <Blank icon={Swords} title={t('farm.noLines')} text={t('farm.noLinesHint')} /> :
        maps.map(atlas => <div key={atlas.id} className="farm-map">
          <h3>{mapName(atlas.id)}</h3>
          <ul className="farm-lines">{lines.filter(line => line.mapId === atlas.id).map(line => <li key={line.id}>
            <label><input type="checkbox" disabled={active} checked={farm.checked.some(item => item.id === line.id)}
              onChange={() => farm.toggle(line.id)} /><span>{line.name}</span></label>
            {held.has(line.id) && <small className="farm-held">{t('farm.held')}</small>}
          </li>)}</ul>
        </div>)}
    </section>
    <section className="farm-card">
      <div className="caption"><h2>{t('farm.loop')}</h2></div>
      <Field label={t('farm.rounds')} help={t('farm.roundsHint')}>
        <Numeric value={farm.loop.rounds} min={farmLoopLimits.rounds.min} max={farmLoopLimits.rounds.max} step={1}
          onChange={rounds => { if (validNumber(rounds, { ...farmLoopLimits.rounds, step: 1 })) farm.setLoop({ ...farm.loop, rounds }) }} />
      </Field>
      <Switch label={t('farm.multi')} help={t('farm.multiHint')} checked={farm.loop.multi}
        onChange={multi => farm.setLoop({ ...farm.loop, multi })} />
      {farm.loop.multi && <Field label={t('farm.cooldown')} help={t('farm.cooldownHint')}>
        <Numeric value={farm.loop.cooldownMin} min={farmLoopLimits.cooldownMin.min} max={farmLoopLimits.cooldownMin.max}
          onChange={cooldownMin => { if (validNumber(cooldownMin, farmLoopLimits.cooldownMin)) farm.setLoop({ ...farm.loop, cooldownMin }) }} />
      </Field>}
      <button className="button primary" disabled={busy || active || starting || !farm.checked.length}
        onClick={() => run(() => start(farm.jobs()))}>{t('farm.start')}</button>
      {snapshot?.plugin === 'farm' && <p className="farm-status"><StateTag snapshot={snapshot} />{t(snapshot.status)}</p>}
    </section>
    <section className="farm-card farm-records">
      <div className="caption"><h2>{t('farm.records')}</h2></div>
      <FarmRecords records={records} lineName={nameOf} />
      <small className="wf-hint">{t('farm.recordsHint')}</small>
    </section>
  </div>
}
