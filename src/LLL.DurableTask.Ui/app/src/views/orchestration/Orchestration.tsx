import { Delete, Replay, Stop } from "@mui/icons-material";
import { LoadingButton } from "@mui/lab";
import {
  Box, Breadcrumbs, Button, LinearProgress, Link, Paper, Stack, Tab, Tabs, Typography,
} from "@mui/material";
import { keepPreviousData, useMutation, useQuery } from "@tanstack/react-query";
import { useConfirm } from "material-ui-confirm";
import { useSnackbar } from "notistack";
import { useState } from "react";
import { Link as RouterLink, useNavigate, useParams } from "react-router";
import { ErrorAlert } from "../../components/ErrorAlert";
import { ReasonDialog } from "../../components/ReasonDialog";
import { AutoRefreshButton } from "../../components/RefreshButton";
import { useApiClient } from "../../hooks/useApiClient";
import { useQueryState } from "../../hooks/useQueryState";
import { useRefreshInterval } from "../../hooks/useRefreshInterval";
import { ExecutionsList } from "./ExecutionsList";
import { HistoryTable } from "./HistoryTable";
import { RaiseEvent } from "./RaiseEvent";
import { State } from "./State";

type TabValue = "state" | "history" | "executions" | "raise_event" | "json";

export function Orchestration() {
  const api = useApiClient();
  const navigate = useNavigate();
  const confirm = useConfirm();
  const { enqueueSnackbar, closeSnackbar } = useSnackbar();
  const params = useParams<{ instanceId: string; executionId: string }>();

  const instanceId = params.instanceId ? decodeURIComponent(params.instanceId) : "";
  const executionId = params.executionId ? decodeURIComponent(params.executionId) : "";

  const [tab, setTab] = useQueryState<TabValue>("tab", "state");
  const [refreshInterval, setRefreshInterval] = useRefreshInterval("orchestration");
  const [reasonDialog, setReasonDialog] = useState<{
    action: string;
    toast: string;
    run: (reason: string) => Promise<void>;
  } | null>(null);

  const showError = (err: unknown) =>
    enqueueSnackbar(String(err), {
      variant: "error",
      persist: true,
      action: (key) => <Button color="inherit" onClick={() => closeSnackbar(key)}>Dismiss</Button>,
    });

  const stateQuery = useQuery({
    queryKey: ["orchestration", instanceId, executionId],
    queryFn: () => api.getOrchestrationState(instanceId, executionId),
    refetchInterval: refreshInterval ? refreshInterval * 1000 : undefined,
  });

  const execId = stateQuery.data?.orchestrationInstance.executionId;
  const canHistory = api.isAuthorized("OrchestrationsGetExecutionHistory");

  const historyQuery = useQuery({
    queryKey: ["orchestration", instanceId, execId, "history", stateQuery.dataUpdatedAt],
    queryFn: () => api.getOrchestrationHistory(instanceId, execId!),
    placeholderData: keepPreviousData,
    enabled: Boolean(execId) && canHistory,
  });

  const purgeMutation = useMutation({
    mutationFn: () => api.purgeOrchestration(instanceId),
  });

  const handlePurge = async () => {
    const { confirmed } = await confirm({
      description: "This action is irreversible. Do you confirm the purge of this instance?",
    });
    if (!confirmed) return;
    try {
      await purgeMutation.mutateAsync();
      enqueueSnackbar("Instance purged", { variant: "success" });
      navigate("/orchestrations");
    } catch (err) {
      showError(err);
    }
  };

  const reasonActions = [
    api.isAuthorized("OrchestrationsTerminate") && {
      label: "Terminate", icon: <Stop />, toast: "Termination requested",
      run: (reason: string) => api.terminateOrchestration(instanceId, { reason }),
    },
    api.hasFeature("Rewind") && api.isAuthorized("OrchestrationsRewind") && {
      label: "Rewind", icon: <Replay />, toast: "Failures rewound",
      run: (reason: string) => api.rewindOrchestration(instanceId, { reason }),
    },
  ].filter(Boolean) as Array<{ label: string; icon: React.ReactNode; toast: string; run: (reason: string) => Promise<void> }>;

  const tabs: Array<{ value: TabValue; label: string; show?: boolean }> = [
    { value: "state", label: "State" },
    { value: "history", label: "History", show: canHistory },
    { value: "executions", label: "Executions", show: api.hasFeature("StatePerExecution") },
    { value: "raise_event", label: "Raise Event", show: api.isAuthorized("OrchestrationsRaiseEvent") },
    { value: "json", label: "Json" },
  ];

  const error = stateQuery.error ?? historyQuery.error;

  return (
    <Box sx={{ "& > :not(:last-child)": { mb: 1 } }}>
      <Breadcrumbs aria-label="breadcrumb">
        <Link component={RouterLink} to="/orchestrations" underline="hover">Orchestrations</Link>
        {executionId ? (
          <Link component={RouterLink} to={`/orchestrations/${encodeURIComponent(instanceId)}`} underline="hover">
            {instanceId}
          </Link>
        ) : (
          <Typography color="textPrimary">{instanceId}</Typography>
        )}
        {executionId && <Typography color="textPrimary">{executionId}</Typography>}
      </Breadcrumbs>

      <Stack
        direction="row"
        sx={{
          flexWrap: "wrap",
          alignItems: "center",
          rowGap: 1,
          columnGap: 2,
          width: "100%",
          minWidth: 0,
        }}
      >
        <AutoRefreshButton
          onClick={stateQuery.refetch}
          refreshInterval={refreshInterval}
          setRefreshInterval={setRefreshInterval}
        />
        {stateQuery.isSuccess && (
          <Box
            sx={{
              display: "flex",
              flexWrap: "wrap",
              gap: 1,
              flex: "1 1 auto",
              justifyContent: { xs: "flex-start", sm: "flex-end" },
              minWidth: 0,
            }}
          >
            {reasonActions.map((act) => (
              <Button
                key={act.label}
                variant="outlined"
                size="small"
                startIcon={act.icon}
                onClick={() =>
                  setReasonDialog({ action: act.label, toast: act.toast, run: act.run })
                }
                sx={{ minWidth: "auto", whiteSpace: "nowrap" }}
              >
                {act.label}
              </Button>
            ))}
            {api.isAuthorized("OrchestrationsPurgeInstance") && (
              <LoadingButton
                variant="outlined"
                color="error"
                size="small"
                startIcon={<Delete />}
                loading={purgeMutation.isPending}
                loadingPosition="start"
                onClick={handlePurge}
                sx={{ minWidth: "auto", whiteSpace: "nowrap" }}
              >
                Purge
              </LoadingButton>
            )}
          </Box>
        )}
      </Stack>

      <LinearProgress sx={{ height: 4, my: 0.5, opacity: stateQuery.isFetching || historyQuery.isFetching ? 1 : 0 }} />
      {error && <Box sx={{ mb: 2 }}><ErrorAlert error={error} /></Box>}

      <Paper variant="outlined">
        <Tabs value={tab} onChange={(_, v) => setTab(v)} indicatorColor="primary" textColor="primary" variant="scrollable">
          {tabs.filter((t) => t.show !== false).map((t) => <Tab key={t.value} value={t.value} label={t.label} />)}
        </Tabs>
        {stateQuery.data && (
          <>
            {tab === "state" && <State state={stateQuery.data} definedExecutionId={Boolean(executionId)} />}
            {tab === "history" && canHistory && historyQuery.data && <HistoryTable historyEvents={historyQuery.data} />}
            {tab === "executions" && api.hasFeature("StatePerExecution") && (
              <ExecutionsList instanceId={instanceId} currentExecutionId={execId!} />
            )}
            {tab === "raise_event" && api.isAuthorized("OrchestrationsRaiseEvent") && (
              <Box sx={{ p: 2 }}><RaiseEvent instanceId={instanceId} onRaiseEvent={stateQuery.refetch} /></Box>
            )}
            {tab === "json" && (
              <Box sx={{ p: 2 }}>
                <pre style={{ whiteSpace: "pre-wrap", wordBreak: "break-all" }}>
                  {JSON.stringify({ state: stateQuery.data, history: historyQuery.data }, null, 2)}
                </pre>
              </Box>
            )}
          </>
        )}
      </Paper>

      <ReasonDialog
        open={!!reasonDialog}
        title={reasonDialog?.action ?? ""}
        description={`Provide a reason for the ${reasonDialog?.action.toLowerCase()}.`}
        onClose={() => setReasonDialog(null)}
        onConfirm={async (reason) => {
          const dialog = reasonDialog;
          setReasonDialog(null);
          if (!dialog) return;
          try {
            await dialog.run(reason);
            enqueueSnackbar(dialog.toast, { variant: "success" });
            stateQuery.refetch();
          } catch (err) {
            showError(err);
          }
        }}
      />
    </Box>
  );
}