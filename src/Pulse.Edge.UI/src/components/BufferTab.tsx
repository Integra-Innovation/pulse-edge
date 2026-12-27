import { Layers } from 'lucide-react';
import { useTranslation } from 'react-i18next';
import BufferCapacityPanel from './BufferCapacityPanel';
import type { BufferTelemetryItem, OeeOutboxItem } from '../types';

const formatToLocalTime = (dateStr: string | null | undefined) => {
  if (!dateStr) return '';
  let utcStr = dateStr;
  if (!utcStr.endsWith('Z') && !utcStr.includes('+') && !utcStr.includes('GMT')) {
    utcStr = utcStr.replace(' ', 'T') + 'Z';
  }
  return new Date(utcStr).toLocaleString();
};

interface MetricWithQuality {
  name: string;
  value: number | null;
  quality: string;
}

function parseMetricsAndQualities(metricsJson: string, qualitiesJson?: string): MetricWithQuality[] {
  try {
    const metrics = JSON.parse(metricsJson || '{}') as Record<string, number | null>;
    const qualities = JSON.parse(qualitiesJson || '{}') as Record<string, string>;
    
    const allKeys = Array.from(new Set([...Object.keys(metrics), ...Object.keys(qualities)])).sort();
    
    return allKeys.map(name => ({
      name,
      value: metrics[name] !== undefined ? metrics[name] : null,
      quality: qualities[name] || 'Good'
    }));
  } catch {
    return [];
  }
}

function fmtVal(v: number): string {
  if (Math.abs(v) >= 1000) return v.toFixed(1);
  if (Math.abs(v) >= 100) return v.toFixed(2);
  return v.toFixed(3);
}

interface BufferTabProps {
  bufferTelemetry: BufferTelemetryItem[];
  oeeOutbox: OeeOutboxItem[];
}

export default function BufferTab({ bufferTelemetry, oeeOutbox }: BufferTabProps) {
  const { t } = useTranslation();
  return (
    <div className="tab-stack">
      <div className="page-header">
        <div className="page-header-info">
          <h2 className="page-header-title">
            <Layers size={24} className="page-header-icon" />
            {t('buffer.title')}
          </h2>
          <p className="page-header-desc">
            {t('buffer.subtitle')}
          </p>
        </div>
      </div>

      <BufferCapacityPanel />

      <div className="panel">
        <div className="panel-header">
          <div className="panel-header-col">
            <h2 className="panel-title">Pending Telemetry Queue</h2>
            <span className="panel-subtitle">
              The newest 50 rows waiting for the cloud. Each row = one stream snapshot (all metrics merged by poll tick)
            </span>
          </div>
        </div>

        <div className="table-scroll-md">
          {bufferTelemetry.length === 0 ? (
            <div className="table-empty">Queue is empty — sync is draining to cloud.</div>
          ) : (
            <table className="data-table">
              <thead>
                <tr>
                  <th className="col-id">ID</th>
                  <th className="col-stream">Stream</th>
                  <th className="col-time">Buffered At</th>
                  <th>Metrics</th>
                  <th className="col-retries">Retries</th>
                  <th className="col-status">Status</th>
                </tr>
              </thead>
              <tbody>
                {bufferTelemetry.map((item) => {
                  const combinedMetrics = parseMetricsAndQualities(item.metricsJson, item.qualitiesJson);
                  return (
                    <tr key={item.id}>
                      <td className="cell-mono-secondary">#{item.id}</td>
                      <td><span className="stream-badge">{item.dataSourceId}</span></td>
                      <td className="cell-mono-nowrap">{formatToLocalTime(item.timestamp)}</td>
                      <td>
                        {combinedMetrics.length === 0 ? (
                          <span className="metric-empty">{item.metricsJson}</span>
                        ) : (
                          <div className="metric-chip-list">
                            {combinedMetrics.map(({ name, value, quality }) => {
                              const isGood = quality === 'Good';
                              const qualityClass = isGood ? 'is-good' : quality.toLowerCase().includes('timeout') ? 'is-timeout' : 'is-error';
                              const displayVal = value !== null ? fmtVal(value) : quality;
                              
                              return (
                                <span 
                                  key={name} 
                                  title={`${name} = ${value !== null ? value : 'N/A'} (Quality: ${quality})`} 
                                  className={`metric-chip ${qualityClass}`}
                                >
                                  <span className="metric-chip-name">{name}</span>
                                  <span className="metric-chip-value">{displayVal}</span>
                                </span>
                              );
                            })}
                          </div>
                        )}
                      </td>
                      <td className="cell-center">
                        {item.retryCount > 0 ? (
                          <span className="badge warning">{item.retryCount}</span>
                        ) : (
                          <span className="text-secondary">—</span>
                        )}
                      </td>
                      <td>
                        <span className={`badge ${item.isSending ? 'warning' : 'info'}`}>
                          {item.isSending ? '⬆ Syncing' : '⏸ Buffered'}
                        </span>
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          )}
        </div>
      </div>

      <div className="panel">
        <div className="panel-header">
          <div className="panel-header-col">
            <h2 className="panel-title">OEE Outbox — <code>OeeOutboxMessages</code></h2>
            <span className="panel-subtitle">
              Machine state transitions and syncs awaiting cloud acknowledgment (dedup key: channel + seq)
            </span>
          </div>
          <span className="badge info">{oeeOutbox.length} message{oeeOutbox.length !== 1 ? 's' : ''}</span>
        </div>

        <div className="table-scroll-sm">
          {oeeOutbox.length === 0 ? (
            <div className="table-empty">Outbox is empty — all OEE events acknowledged by the cloud.</div>
          ) : (
            <table className="data-table">
              <thead>
                <tr>
                  <th className="col-id">Seq</th>
                  <th>Type</th>
                  <th>State</th>
                  <th>Counters</th>
                  <th className="col-time">Observed At</th>
                  <th className="col-retries">Retries</th>
                  <th className="col-status">Status</th>
                </tr>
              </thead>
              <tbody>
                {oeeOutbox.map((item) => (
                  <tr key={item.id}>
                    <td className="cell-mono-secondary">#{item.seq}</td>
                    <td><span className="event-badge">{item.type}</span></td>
                    <td>
                      <span className={`badge ${item.state === 'running' ? 'info' : 'warning'}`}>
                        {item.state}{item.code ? ` (${item.code})` : ''}
                      </span>
                    </td>
                    <td className="cell-mono-code">
                      {item.goodCount !== null
                        ? `good ${item.goodCount}${item.rejectCount !== null ? ` / reject ${item.rejectCount}` : ''}`
                        : '—'}
                    </td>
                    <td className="cell-mono-nowrap">{formatToLocalTime(item.ts)}</td>
                    <td className="cell-center">
                      {item.retryCount > 0 ? (
                        <span className="badge warning">{item.retryCount}</span>
                      ) : (
                        <span className="text-secondary">—</span>
                      )}
                    </td>
                    <td>
                      <span className={`badge ${item.isSending ? 'warning' : 'info'}`}>
                        {item.isSending ? '⬆ Syncing' : '⏸ Buffered'}
                      </span>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          )}
        </div>
      </div>
    </div>
  );
}
