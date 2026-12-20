import { Clear, Delete, Replay, Stop } from "@mui/icons-material";
import { LoadingButton } from "@mui/lab";
import {
  Box, Button, Checkbox, Chip, Link, Paper, Stack, Table, TableBody, TableCell,
  TableContainer, TableHead, TableRow, Toolbar, Typography, useMediaQuery,
} from "@mui/material";
import { useConfirm } from "material-ui-confirm";
import { useSnackbar } from "notistack";
import { useState } from "react";
import { Link as RouterLink } from "react-router";
import { ReasonDialog } from "../../components/ReasonDialog";
import { useApiClient } from "../../hooks/useApiClient";
import { OrchestrationState, OrchestrationsResponse, OrchestrationStatus } from "../../models/ApiModels";
import { formatDateTime } from "../../utils/date-utils";

const CHIP_COLORS: Record<OrchestrationStatus, "default" | "info" | "success" | "primary" | "error" | "warning"> = {
  Pending: "default", Running: "info", Completed: "success", ContinuedAsNew: "primary",
  Failed: "error", Canceled: "default", Terminated: "warning",
};

const HEADERS = ["InstanceId", "ExecutionId", "Name", "Status", "CreatedTime", "LastUpdatedTime"];

interface Props {
  result: OrchestrationsResponse | undefined;
  onAction?: () => void;
}

export function OrchestrationsTable({ result, onAction }: Props) {
  const api = useApiClient();
  const confirm = useConfirm();
  const { enqueueSnackbar } = useSnackbar();
  const isMobile = useMediaQuery("(max-width: 599px)");

  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [loading, setLoading] = useState<string | null>(null);
  const [pendingAction, setPendingAction] = useState<{
    label: string;
    run: (id: string, reason?: string) => Promise<void>;
  } | null>(null);

  const rows = result?.orchestrationState ?? [];
  const ids = rows.map((o) => o.orchestrationInstance.instanceId);
  const selectedIds = ids.filter((id) => selected.has(id));
  const allSelected = ids.length > 0 && selectedIds.length === ids.length;
  const showTags = api.hasFeature("Tags");
  const showExecLink = api.hasFeature("StatePerExecution");

  const actions = [
    api.isAuthorized("OrchestrationsTerminate") && {
      label: "Terminate", icon: <Stop />, needsReason: true,
      run: (id: string, reason?: string) => api.terminateOrchestration(id, { reason: reason! }),
    },
    api.hasFeature("Rewind") && api.isAuthorized("OrchestrationsRewind") && {
      label: "Rewind", icon: <Replay />, needsReason: true,
      run: (id: string, reason?: string) => api.rewindOrchestration(id, { reason: reason! }),
    },
    api.isAuthorized("OrchestrationsPurgeInstance") && {
      label: "Purge", icon: <Delete />, needsReason: false, color: "error" as const,
      run: (id: string) => api.purgeOrchestration(id),
    },
  ].filter(Boolean) as Array<{
    label: string; icon: React.ReactNode; needsReason: boolean; color?: "error";
    run: (id: string, reason?: string) => Promise<void>;
  }>;

  const canSelect = actions.length > 0;
  const clearSelection = () => setSelected(new Set());

  const toggle = (id?: string) =>
    setSelected((prev) => {
      if (!id) return allSelected ? new Set() : new Set(ids);
      const next = new Set(prev);
      next.has(id) ? next.delete(id) : next.add(id);
      return next;
    });

  const rowCheckbox = (id?: string) =>
    canSelect && (
      <Checkbox
        size={isMobile ? "small" : "medium"}
        checked={id ? selected.has(id) : allSelected}
        indeterminate={!id && selectedIds.length > 0 && !allSelected}
        onChange={() => toggle(id)}
        slotProps={!id ? { input: { "aria-label": "Select all orchestrations" } } : undefined}
      />
    );

  const execute = async (label: string, run: (id: string, reason?: string) => Promise<void>, reason?: string) => {
    const batch = [...selectedIds];
    setLoading(label);
    let ok = 0, fail = 0;
    for (const id of batch) {
      try { await run(id, reason); ok++; } catch { fail++; }
    }
    setLoading(null);
    enqueueSnackbar(`${label}: ${ok} succeeded${fail ? `, ${fail} failed` : ""}`, { variant: fail ? "warning" : "success" });
    clearSelection();
    onAction?.();
  };

  const triggerAction = async (act: (typeof actions)[number]) => {
    if (act.needsReason) return setPendingAction({ label: act.label, run: act.run });
    const { confirmed } = await confirm({ description: `This will ${act.label} ${selectedIds.length} orchestration(s). Continue?` });
    if (confirmed) await execute(act.label, act.run);
  };

  const renderRow = (o: OrchestrationState) => {
    const { instanceId, executionId } = o.orchestrationInstance;
    const color = CHIP_COLORS[o.orchestrationStatus] ?? "default";
    const tags = showTags && o.tags ? Object.entries(o.tags) : [];
    return {
      instanceId,
      checked: selected.has(instanceId),
      chip: <Chip size="small" label={o.orchestrationStatus} color={color} variant={color === "default" ? "outlined" : "filled"} />,
      instanceLink: <Link component={RouterLink} to={`/orchestrations/${encodeURIComponent(instanceId)}`} underline="hover">{instanceId}</Link>,
      execNode: showExecLink
        ? <Link component={RouterLink} to={`/orchestrations/${encodeURIComponent(instanceId)}/${encodeURIComponent(executionId)}`} underline="hover">{executionId}</Link>
        : executionId,
      tagChips: tags.length > 0 && tags.map(([k, v]) => <Chip key={k} size="small" variant={isMobile ? "outlined" : "filled"} label={`${k}: ${v}`} />),
    };
  };

  return (
    <>
      {selectedIds.length > 0 && (
        <Toolbar variant="dense" sx={{ bgcolor: "action.selected", flexWrap: "wrap", gap: 1 }}>
          <Typography sx={{ flex: 1, minWidth: 0 }} variant="subtitle2">{selectedIds.length} selected</Typography>
          <Stack direction="row" spacing={1} sx={{ flexWrap: "wrap" }}>
            {actions.map((act) => (
              <LoadingButton
                key={act.label} size="small" color={act.color} startIcon={act.icon}
                loading={loading === act.label} loadingPosition="start" disabled={loading !== null}
                onClick={() => triggerAction(act)}
              >
                {act.label}
              </LoadingButton>
            ))}
            <Button size="small" color="inherit" startIcon={<Clear />} disabled={loading !== null} onClick={clearSelection}>
              Clear
            </Button>
          </Stack>
        </Toolbar>
      )}

      {isMobile ? (
        <Stack spacing={1} sx={{ p: 1.5 }}>
          {canSelect && rows.length > 0 && (
            <Stack direction="row" spacing={1} sx={{ alignItems: "center", px: 0.5 }}>
              {rowCheckbox()}
              <Typography variant="body2" color="text.secondary">
                {selectedIds.length > 0 ? `${selectedIds.length} of ${ids.length} selected` : `Select all (${ids.length})`}
              </Typography>
            </Stack>
          )}
          {rows.map((o) => {
            const m = renderRow(o);
            return (
              <Paper key={m.instanceId} variant="outlined" sx={{ p: 1.5, bgcolor: m.checked ? "action.selected" : "background.default" }}>
                <Stack spacing={1}>
                  <Stack direction="row" spacing={1} sx={{ alignItems: "center", flexWrap: "wrap" }}>
                    {rowCheckbox(m.instanceId)}
                    <Box sx={{ fontWeight: 600, fontSize: "1rem", wordBreak: "break-all", flex: "1 1 auto", minWidth: 0 }}>{m.instanceLink}</Box>
                    {m.chip}
                  </Stack>
                  <Typography variant="subtitle1">{o.name}</Typography>
                  <Stack direction={{ xs: "column", sm: "row" }} spacing={1} sx={{ color: "text.secondary" }}>
                    <Typography variant="body2">Created: {formatDateTime(o.createdTime)}</Typography>
                    <Typography variant="body2">Updated: {formatDateTime(o.lastUpdatedTime)}</Typography>
                  </Stack>
                  <Typography variant="body2" sx={{ wordBreak: "break-all" }}>Execution: {m.execNode}</Typography>
                  {m.tagChips && <Box sx={{ display: "flex", flexWrap: "wrap", gap: 0.5 }}>{m.tagChips}</Box>}
                </Stack>
              </Paper>
            );
          })}
        </Stack>
      ) : (
        <TableContainer sx={{ overflowX: "auto" }}>
          <Table sx={{ tableLayout: "fixed", wordBreak: "break-word", minWidth: 760 }}>
            <TableHead>
              <TableRow>
                {canSelect && <TableCell padding="checkbox">{rowCheckbox()}</TableCell>}
                {[...HEADERS, ...(showTags ? ["Tags"] : [])].map((h) => <TableCell key={h}>{h}</TableCell>)}
              </TableRow>
            </TableHead>
            <TableBody>
              {rows.map((o) => {
                const m = renderRow(o);
                return (
                  <TableRow key={m.instanceId} selected={m.checked}>
                    {canSelect && <TableCell padding="checkbox">{rowCheckbox(m.instanceId)}</TableCell>}
                    <TableCell>{m.instanceLink}</TableCell>
                    <TableCell>{m.execNode}</TableCell>
                    <TableCell>{o.name}</TableCell>
                    <TableCell>{m.chip}</TableCell>
                    <TableCell>{formatDateTime(o.createdTime)}</TableCell>
                    <TableCell>{formatDateTime(o.lastUpdatedTime)}</TableCell>
                    {showTags && <TableCell padding="none"><Box sx={{ display: "flex", flexWrap: "wrap", mx: 1.5, gap: 0.5 }}>{m.tagChips}</Box></TableCell>}
                  </TableRow>
                );
              })}
            </TableBody>
          </Table>
        </TableContainer>
      )}

      <ReasonDialog
        open={!!pendingAction}
        title={pendingAction?.label ?? ""}
        description={`This will ${pendingAction?.label.toLowerCase()} ${selectedIds.length} orchestration(s).`}
        onClose={() => setPendingAction(null)}
        onConfirm={(reason) => {
          const act = pendingAction;
          setPendingAction(null);
          if (act) void execute(act.label, act.run, reason);
        }}
      />
    </>
  );
}
