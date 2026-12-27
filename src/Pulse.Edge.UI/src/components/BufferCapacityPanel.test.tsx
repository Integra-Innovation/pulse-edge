import { beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import BufferCapacityPanel from './BufferCapacityPanel';
import { jsonResponse } from '../test/http';
import type { BufferStatus } from '../types';

const auth = vi.hoisted(() => ({ role: 'Admin' }));
vi.mock('../context/auth', () => ({ useAuth: () => ({ user: { id: '1', username: 'u', role: auth.role } }) }));
const confirmMock = vi.hoisted(() => vi.fn());
vi.mock('../hooks/useConfirm', () => ({ useConfirm: () => confirmMock }));

const GB = 1024 ** 3;
const base: BufferStatus = {
  profile: 'small', usedBytes: 0, maxBytes: 4 * GB, minFreeBytes: GB, diskFreeBytes: 20 * GB, memorySeconds: 5, backfillRowsPerSecond: 500,
  pendingRows: 0, memoryRows: 0, oldestPendingUtc: null, rowsPerSecond: 2, daysAtCurrentRate: 40, maxDays: 7, rejectedRows: 0,
  settings: { maxBufferMb: null, minFreeDiskMb: null, memorySeconds: null, backfillRowsPerSecond: null },
};

function show(status: Partial<BufferStatus>, onPut: (body: unknown) => Response = () => jsonResponse(200, base)) {
  const puts: unknown[] = [];
  const fetchMock = vi.fn(async (_url: string, init?: RequestInit) => {
    if (init?.method === 'PUT') {
      const body = JSON.parse(init.body as string);
      puts.push(body);
      return onPut(body);
    }
    return jsonResponse(200, { ...base, ...status });
  });
  vi.stubGlobal('fetch', fetchMock);
  render(<BufferCapacityPanel />);
  return { puts, fetchMock };
}

beforeEach(() => { auth.role = 'Admin'; });

describe('BufferCapacityPanel', () => {
  it('promises no more than the seven-day target, whatever the disk could hold', async () => {
    show({});
    const panel = await screen.findByTestId('buffer-capacity');
    expect(panel).toHaveTextContent('Can hold7 days');
    expect(panel).toHaveTextContent('Automatic: small machine');
    expect(panel).not.toHaveTextContent('full before');
  });

  it('says so when this machine cannot hold seven days', async () => {
    show({ daysAtCurrentRate: 2.34 });
    const panel = await screen.findByTestId('buffer-capacity');
    expect(panel).toHaveTextContent('About 2.3 days');
    expect(panel).toHaveTextContent('full before 7 days');
  });

  it('sends an empty field as automatic', async () => {
    const { puts } = show({});
    await userEvent.click(await screen.findByRole('button', { name: 'Change limits' }));
    await userEvent.type(screen.getByLabelText('Size limit (MB)'), '800');
    await userEvent.click(screen.getByRole('button', { name: 'Save limits' }));
    await waitFor(() => expect(puts).toEqual([{ maxBufferMb: 800, minFreeDiskMb: null, memorySeconds: null, backfillRowsPerSecond: null }]));
  });

  it('shows why a limit was refused and keeps the form open', async () => {
    show({}, () => jsonResponse(400, { error: 'The size limit must be between 64 MB and 10 MB.' }));
    await userEvent.click(await screen.findByRole('button', { name: 'Change limits' }));
    await userEvent.type(screen.getByLabelText('Size limit (MB)'), '1');
    await userEvent.click(screen.getByRole('button', { name: 'Save limits' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('must be between');
    expect(screen.getByLabelText('Size limit (MB)')).toHaveValue(1);
  });

  it('deletes refused readings only after a confirmation', async () => {
    const { fetchMock } = show({ rejectedRows: 3 });
    expect(await screen.findByTestId('buffer-refused')).toHaveTextContent('refused 3 readings');
    const deletes = () => fetchMock.mock.calls.filter(([, init]) => init?.method === 'DELETE').length;
    confirmMock.mockResolvedValueOnce(false);
    await userEvent.click(screen.getByRole('button', { name: 'Delete' }));
    expect(deletes()).toBe(0);
    confirmMock.mockResolvedValueOnce(true);
    await userEvent.click(screen.getByRole('button', { name: 'Delete' }));
    await waitFor(() => expect(deletes()).toBe(1));
  });

  it('sends refused readings again, and says why when the cloud cannot take them yet', async () => {
    const { fetchMock } = show({ rejectedRows: 3 });
    await screen.findByTestId('buffer-refused');
    fetchMock.mockImplementationOnce(async () => jsonResponse(409, { error: 'no' }));
    await userEvent.click(screen.getByRole('button', { name: 'Send again' }));
    expect(fetchMock).toHaveBeenCalledWith('/api/buffer/rejected/retry', { method: 'POST' });
    expect(await screen.findByRole('alert')).toHaveTextContent('has not confirmed yet');
  });

  it('a read-only user can look and export but not change', async () => {
    auth.role = 'ReadOnly';
    show({ rejectedRows: 3 });
    await screen.findByTestId('buffer-refused');
    expect(screen.queryByRole('button', { name: 'Change limits' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Send again' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Delete' })).toBeNull();
    expect(screen.getByRole('link', { name: /Export CSV/ })).toHaveAttribute('href', '/api/buffer/rejected/export');
  });
});
