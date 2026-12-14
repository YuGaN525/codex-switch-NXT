import { useEffect, useRef, useState } from 'react'
import { Building2, CircleAlert, Clock3, Layers3, RefreshCw, UserRound } from 'lucide-react'
import type { ProfileSummary, WorkspaceQuota, WorkspaceReport } from '../../shared/contracts'
import { formatDateTime, type Language, type Translator } from './locales/i18n'
import { Dialog, Pending } from './ui'
import { exhausted, UsageMeters } from './UsageMeters'

type Appearance = { language: Language; t: Translator }

function WorkspaceCard({ item, index, language, t, disabled, onCheck }: Appearance & {
  item: WorkspaceQuota; index: number; disabled: boolean; onCheck: (index: number) => void
}) {
  const hasWindows = !!(item.fiveHour || item.weekly || item.monthly || item.hasUnrecognizedWindows)
  const name = item.name ?? (item.personal ? t('workspaces.personal') : t('workspaces.unnamed', { number: index + 1 }))
  const Icon = item.personal ? UserRound : Building2
  return <article className="workspace-quota" data-selected={item.selected} data-exhausted={exhausted(item)}>
    <header>
      <span className="workspace-quota__icon"><Icon size={18} /></span>
      <div className="workspace-quota__title">
        <h3><bdi>{name}</bdi></h3>
        <span>{item.planName === 'Free' ? t('resets.free') : item.planName || t('resets.unknown')}</span>
      </div>
      {item.selected && <span className="workspace-quota__selected">{t('workspaces.selected')}</span>}
    </header>
    {item.status !== 'ok'
      ? <p className="limit-warning"><CircleAlert size={15} />{t(item.lookupTicket
        ? 'workspaces.scoped' : `workspaces.${item.status}`)}</p>
      : <>
        {hasWindows ? <UsageMeters usage={item} language={language} t={t} />
          : <p className="limit-warning limit-warning--pending"><Clock3 size={14} />{t('limits.noWindows')}</p>}
        {item.resetCredits !== null && <div className="banked-credits">
          {t('resets.bankedCount', { count: item.resetCredits })}
        </div>}
      </>}
    {item.lookupTicket && <button type="button" className="button" disabled={disabled}
      onClick={() => onCheck(index)}>{t('workspaces.temporary')}</button>}
  </article>
}

export function WorkspaceLimits({ profile, language, t, onClose }: Appearance & {
  profile: ProfileSummary; onClose: () => void
}) {
  const [report, setReport] = useState<WorkspaceReport | null>(null)
  const [error, setError] = useState<'changed' | 'signIn' | 'limited' | 'unavailable' | 'restoreFailed' | null>(null)
  const [confirmIndex, setConfirmIndex] = useState<number | null>(null)
  const [switching, setSwitching] = useState(false)
  const [refresh, setRefresh] = useState(0)
  const request = useRef(0)

  useEffect(() => {
    const id = ++request.current
    async function read() {
      try {
        const response = await window.codexSwitcher.invoke<WorkspaceReport>('getWorkspaceLimits', { name: profile.name })
        if (request.current !== id) return
        if (response.ok && response.data?.workspaces?.length) setReport(response.data)
        else {
          const reason = response.error
          setError(reason === 'workspaces.changed' ? 'changed' : reason === 'workspaces.signIn' ? 'signIn'
            : reason === 'workspaces.limited' ? 'limited' : 'unavailable')
        }
      } catch {
        if (request.current === id) setError('unavailable')
      }
    }
    // Only query after a deliberate open or refresh, never on the regular account poll.
    void Promise.resolve().then(() => { if (request.current === id) return read() })
    return () => { ++request.current }
  }, [profile.name, refresh])

  const target = confirmIndex !== null ? report?.workspaces[confirmIndex] : null
  async function checkOnce() {
    if (!report || confirmIndex === null || !target?.lookupTicket || switching) return
    const index = confirmIndex
    setSwitching(true)
    setError(null)
    try {
      const result = await window.codexSwitcher.invoke<WorkspaceQuota>('queryWorkspaceTemporarily',
        { name: profile.name, ticket: target.lookupTicket, confirmed: true })
      if (result.ok && result.data) {
        const item = result.data
        setReport({ ...report, workspaces: report.workspaces.map((row, i) => index === i ? item : row) })
      } else if (result.error === 'workspaces.changed') {
        setReport(null)
        setError('changed')
      } else if (result.error === 'workspaces.limited' || result.error === 'workspaces.signIn' ||
          result.error === 'workspaces.unavailable') {
        const status = result.error === 'workspaces.limited' ? 'limited' :
          result.error === 'workspaces.signIn' ? 'signIn' : 'unavailable'
        setReport({ ...report, workspaces: report.workspaces.map((row, i) =>
          index === i ? { ...row, lookupTicket: null, status } : row) })
      } else setError('restoreFailed')
    } catch {
      // A lost bridge response does not prove the original selection was restored.
      setError('restoreFailed')
    } finally {
      setConfirmIndex(null)
      setSwitching(false)
    }
  }

  const busy = !report && !error
  return <Dialog title={t('workspaces.title')} t={t} onClose={onClose} busy={switching}>
    <div className="workspace-quota-view" aria-busy={busy}>
      <div className="workspace-quota-toolbar">
        <Layers3 size={19} />
        <div>
          <strong><bdi>{profile.displayName}</bdi></strong>
          {report && <span>{t('workspaces.summary', { count: report.workspaces.length,
            date: formatDateTime(report.fetchedAt, language) })}</span>}
        </div>
        <button type="button" className="button" disabled={busy || !!target || error === 'restoreFailed'}
          onClick={() => { setReport(null); setError(null); setRefresh(n => n + 1) }}>
          <RefreshCw size={14} />{t('common.refresh')}
        </button>
      </div>
      {busy && <Pending>{t('workspaces.loading')}</Pending>}
      {error && <p role="alert" className="workspace-quota-message"><CircleAlert size={16} />{t(`workspaces.${error}`)}</p>}
      {report?.incomplete && <p role="status" className="workspace-quota-message">
        <CircleAlert size={16} />{t('workspaces.incomplete')}
      </p>}
      {report && <div className="workspace-quota-list">
        {report.workspaces.map((item, index) => <WorkspaceCard key={index} item={item} index={index}
          disabled={!!target || !!error} onCheck={setConfirmIndex} language={language} t={t} />)}
      </div>}
      <p className="workspace-quota-note">{t('workspaces.note')}</p>
    </div>
    {target && confirmIndex !== null && <Dialog title={t('workspaces.temporary')} t={t}
      onClose={() => setConfirmIndex(null)} busy={switching}>
      <strong><bdi>{target.name || (target.personal ? t('workspaces.personal')
        : t('workspaces.unnamed', { number: confirmIndex + 1 }))}</bdi></strong>
      {switching ? <Pending>{t('workspaces.switching')}</Pending> : <>
        <p className="dialog-copy">{t('workspaces.warning')}</p>
        <div className="dialog-actions">
          <button type="button" className="button" data-initial-focus onClick={() => setConfirmIndex(null)}>{t('common.cancel')}</button>
          <button type="button" className="button button--primary" onClick={() => void checkOnce()}>{t('workspaces.confirm')}</button>
        </div>
      </>}
    </Dialog>}
  </Dialog>
}
