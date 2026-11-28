import { useQuery } from "@tanstack/react-query";
import { api } from "./api";

/// Which AI steps run once a recording is transcribed. Sent with a new recording; whatever is not sent is
/// filled from the user's defaults on the server.
export type RecordingProcessingOptions = {
  autoGenerateSummary: boolean;
  autoGenerateMinutes: boolean;
  autoExtractActions: boolean;
  autoExtractTags: boolean;
  autoGenerateEmbeddings: boolean;
};

/// The server's own default: every step on, as before the options existed. Used until settings load (or if
/// they fail to), so the recorder never sends "all off" just because a request was slow.
export const ALL_PROCESSING_ON: RecordingProcessingOptions = {
  autoGenerateSummary: true,
  autoGenerateMinutes: true,
  autoExtractActions: true,
  autoExtractTags: true,
  autoGenerateEmbeddings: true,
};

/// The order the steps are listed in, with their `workspace` catalogue label keys.
export const PROCESSING_STEPS = [
  ["autoGenerateSummary", "aiOptionsSummary"],
  ["autoGenerateMinutes", "aiOptionsMinutes"],
  ["autoExtractActions", "aiOptionsActions"],
  ["autoExtractTags", "aiOptionsTags"],
  ["autoGenerateEmbeddings", "aiOptionsEmbeddings"],
] as const;

/**
 * The user's default AI steps for new recordings (Settings > Recordings), for the recorder's AI picker to
 * start from.
 *
 * A hook of its own rather than a `useQuery` inside `Recorder`, because the recorder is rendered without a
 * QueryClient in its tests (see `useCalendarRecordingSettings`). The query key is shared, so this costs no
 * extra request.
 */
export function useRecordingProcessingDefaults(): RecordingProcessingOptions {
  const { data } = useQuery({ queryKey: ["user-settings"], queryFn: api.getUserSettings });
  if (!data) return ALL_PROCESSING_ON;
  return {
    autoGenerateSummary: data.defaultAutoGenerateSummary ?? true,
    autoGenerateMinutes: data.defaultAutoGenerateMinutes ?? true,
    autoExtractActions: data.defaultAutoExtractActions ?? true,
    autoExtractTags: data.defaultAutoExtractTags ?? true,
    autoGenerateEmbeddings: data.defaultAutoGenerateEmbeddings ?? true,
  };
}
