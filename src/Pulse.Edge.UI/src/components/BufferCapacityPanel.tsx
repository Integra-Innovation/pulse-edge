import { useCallback, useEffect, useState } from 'react';
import { useTranslation } from 'react-i18next';
import { Download, RotateCw, Trash2 } from 'lucide-react';
import { useAuth } from '../context/auth';
import { useConfirm } from '../hooks/useConfirm';
import type { BufferStatus } from '../types';

const MB = 1024 * 1024;

function formatBytes(bytes: number): string {
  if (bytes >= 1024 * MB) return `${(bytes / (1024 * MB)).toFixed(1)} GB`;
  if (bytes >= MB) return `${(bytes / MB).toFixed(1)} MB`;
  return `${Math.round(bytes / 1024)} KB`;
}

type Field = 'maxBufferMb' | 'minFreeDiskMb' | 'memorySeconds' | 'backfillRowsPerSecond';
type Form = Record<Field, string>;

/** How much outage this machine can hold, the limits behind it, and the readings the cloud refused. */
export default function BufferCapacityPanel() {
  const { t } = useTranslation();
  const { user } = useAuth();
  const isAdmin = user?.role === 'Admin';
  const confirm = useConfirm();
  const [status, setStatus] = useState<BufferStatus | null>(null);
  const [form, setForm] = useState<Form | null>(null); // null = not editing
  const [message, setMessage] = useState('');
  const [isBusy, setIsBusy] = useState(false);

  const load = useCallback(async () => {
    try {
      const response = await fetch('/api/buffer/status');
      if (response.ok) setStatus(await response.json());
    } catch {
      // The page already shows when the edge cannot be reached; keep the last numbers.
    }
  }, []);

  useEffect(() => {
    const first = setTimeout(() => void load(), 0);
    const interval = setInterval(() => void load(), 5000);
    return () => {
      clearTimeout(first);
      clearInterval(interval);
    };
  }, [load]);

  if (!status) return null;

  const { settings } = status;
  const isManual = Object.values(settings).some((value) => value !== null);
  const usedPercent = Math.min(100, (status.usedBytes / status.maxBytes) * 100);
  const days = status.daysAtCurrentRate;
  const reachesTarget = days !== null && days >= status.maxDays;

  const save = async (body: Record<Field, number | null>) => {
    setIsBusy(true);
    setMessage('');
    try {
      const response = await fetch('/api/buffer/settings', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body),
      });
      const result = await response.json();
      if (!response.ok) {
        setMessage(result.error ?? t('buffer.saveFailed'));
        return;
      }
      setStatus(result);
      setForm(null);
    } catch {
      setMessage(t('buffer.saveFailed'));
    } finally {
      setIsBusy(false);
    }
  };

  const saveForm = () => {
    if (!form) return;
    const number = (text: string) => (text.trim() === '' ? null : Number(text));
    void save({
      maxBufferMb: number(form.maxBufferMb),
      minFreeDiskMb: number(form.minFreeDiskMb),
      memorySeconds: number(form.memorySeconds),
      backfillRowsPerSecond: number(form.backfillRowsPerSecond),
    });
  };

  const retryRefused = async () => {
    setIsBusy(true);
    setMessage('');
    try {
      const response = await fetch('/api/buffer/rejected/retry', { method: 'POST' });
      if (!response.ok) setMessage(response.status === 409 ? t('buffer.refusedRetryNotYet') : t('buffer.saveFailed'));
      await load();
    } catch {
      setMessage(t('buffer.saveFailed'));
    } finally {
      setIsBusy(false);
    }
  };

  const deleteRefused = async () => {
    const ok = await confirm({
      title: t('buffer.refusedDeleteTitle'),
      message: t('buffer.refusedDeleteMsg', { count: status.rejectedRows }),
      confirmText: t('buffer.refusedDelete'),
      variant: 'danger',
    });
    if (!ok) return;
    setMessage('');
    const response = await fetch('/api/buffer/rejected', { method: 'DELETE' });
    if (!response.ok) setMessage(t('buffer.saveFailed'));
    await load();
  };

  const field = (name: Field, label: string, hint: string, automatic: number) => form && (
    <div className="form-group">
      <label className="form-label" htmlFor={`buffer-${name}`}>{label}</label>
      <input
        id={`buffer-${name}`}
        className="form-input"
        type="number"
        min="1"
        step="1"
        value={form[name]}
        placeholder={t('buffer.automaticValue', { value: automatic })}
        onChange={(e) => setForm({ ...form, [name]: e.target.value })}
      />
      <small className="form-hint">{hint}</small>
    </div>
  );

  return (
    <div className="panel" data-testid="buffer-capacity">
      <div className="panel-header">
        <div className="panel-header-col">
          <h2 className="panel-title">{t('buffer.capacityTitle')}</h2>
          <span className="panel-subtitle">{t('buffer.capacitySubtitle', { days: status.maxDays })}</span>
        </div>
        <span className="badge info">{isManual ? t('buffer.modeManual') : t('buffer.modeAutomatic', { profile: t(`buffer.profile_${status.profile}`) })}</span>
      </div>

      <div className="buffer-stats">
        <div>
          <span className="buffer-stat-label">{t('buffer.holds')}</span>
          <strong className={days === null || reachesTarget ? '' : 'is-warn'}>
            {days === null ? '—' : reachesTarget ? t('buffer.daysFull', { days: status.maxDays }) : t('buffer.daysAbout', { days: days.toFixed(1) })}
          </strong>
          <small>{days === null ? t('buffer.noRate') : t('buffer.atRate', { rate: status.rowsPerSecond })}</small>
        </div>
        <div>
          <span className="buffer-stat-label">{t('buffer.used')}</span>
          <strong>{formatBytes(status.usedBytes)} / {formatBytes(status.maxBytes)}</strong>
          <div className="buffer-bar" role="progressbar" aria-label={t('buffer.used')} aria-valuemin={0} aria-valuemax={100} aria-valuenow={Math.round(usedPercent)}>
            <span className={usedPercent >= 80 ? 'is-warn' : ''} style={{ width: `${usedPercent}%` }} />
          </div>
        </div>
        <div>
          <span className="buffer-stat-label">{t('buffer.waiting')}</span>
          <strong>{status.pendingRows.toLocaleString()}</strong>
          <small>{status.oldestPendingUtc && status.pendingRows > 0 ? t('buffer.oldest', { time: new Date(status.oldestPendingUtc).toLocaleString() }) : t('buffer.nothingWaiting')}</small>
        </div>
        <div>
          <span className="buffer-stat-label">{t('buffer.diskFree')}</span>
          <strong className={status.diskFreeBytes !== null && status.diskFreeBytes < status.minFreeBytes ? 'is-warn' : ''}>{status.diskFreeBytes === null ? '—' : formatBytes(status.diskFreeBytes)}</strong>
          <small>{t('buffer.keepsFree', { size: formatBytes(status.minFreeBytes) })}</small>
        </div>
      </div>

      {days !== null && !reachesTarget && <p className="buffer-note">{t('buffer.shortNote', { days: status.maxDays })}</p>}

      {isAdmin && !form && (
        <div className="buffer-actions">
          <button
            type="button"
            className="btn-secondary"
            onClick={() => {
              setMessage('');
              setForm({
                maxBufferMb: settings.maxBufferMb?.toString() ?? '',
                minFreeDiskMb: settings.minFreeDiskMb?.toString() ?? '',
                memorySeconds: settings.memorySeconds?.toString() ?? '',
                backfillRowsPerSecond: settings.backfillRowsPerSecond?.toString() ?? '',
              });
            }}
          >
            {t('buffer.changeLimits')}
          </button>
          {isManual && (
            <button type="button" className="btn-secondary" disabled={isBusy} onClick={() => void save({ maxBufferMb: null, minFreeDiskMb: null, memorySeconds: null, backfillRowsPerSecond: null })}>
              {t('buffer.backToAutomatic')}
            </button>
          )}
        </div>
      )}

      {form && (
        <form className="buffer-form" onSubmit={(e) => { e.preventDefault(); saveForm(); }}>
          <div className="buffer-form-grid">
            {field('maxBufferMb', t('buffer.maxLabel'), t('buffer.maxHint'), Math.round(status.maxBytes / MB))}
            {field('minFreeDiskMb', t('buffer.freeLabel'), t('buffer.freeHint'), Math.round(status.minFreeBytes / MB))}
            {field('memorySeconds', t('buffer.memoryLabel'), t('buffer.memoryHint'), status.memorySeconds)}
            {field('backfillRowsPerSecond', t('buffer.speedLabel'), t('buffer.speedHint'), status.backfillRowsPerSecond)}
          </div>
          <div className="buffer-actions">
            <button type="submit" className="btn-primary" disabled={isBusy}>{t('buffer.save')}</button>
            <button type="button" className="btn-secondary" onClick={() => { setForm(null); setMessage(''); }}>{t('buffer.cancel')}</button>
          </div>
        </form>
      )}

      {message && <p className="buffer-note is-error" role="alert">{message}</p>}

      {status.rejectedRows > 0 && (
        <div className="buffer-refused" data-testid="buffer-refused">
          <span><strong>{t('buffer.refusedTitle', { count: status.rejectedRows })}</strong> {t('buffer.refusedMsg')}</span>
          <a className="btn-secondary" href="/api/buffer/rejected/export" download><Download size={14} /> {t('buffer.refusedExport')}</a>
          {isAdmin && <button type="button" className="btn-secondary" disabled={isBusy} onClick={() => void retryRefused()}><RotateCw size={14} /> {t('buffer.refusedRetry')}</button>}
          {isAdmin && <button type="button" className="btn-secondary" onClick={() => void deleteRefused()}><Trash2 size={14} /> {t('buffer.refusedDelete')}</button>}
        </div>
      )}
    </div>
  );
}
