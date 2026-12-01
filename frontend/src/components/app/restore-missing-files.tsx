import { useRef, useState } from "react";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import {
  AlertTriangle,
  Check,
  FolderOpen,
  Loader2,
  Upload,
} from "lucide-react";
import { api, upload } from "@/lib/api";
import { Button } from "@/components/ui/button";
import { Advisory, Card2, errMsg } from "@/components/app/common";

type Missing = {
  count: number;
  items: { id: string; name: string; kind: string; drawings: string[] }[];
};
type Result = { name: string; status: string; restored: number; note?: string };

const PARALLEL = 3;

export function RestoreMissingFiles() {
  const qc = useQueryClient();
  const fileRef = useRef<HTMLInputElement>(null);
  const dirRef = useRef<HTMLInputElement>(null);
  const [busy, setBusy] = useState(false);
  const [done, setDone] = useState(0);
  const [total, setTotal] = useState(0);
  const [results, setResults] = useState<Result[]>([]);
  const missing = useQuery({
    queryKey: ["missing-files"],
    queryFn: () => api.get<Missing>("/api/file-restore"),
    staleTime: 0,
  });

  const run = async (list: FileList | null) => {
    const files = Array.from(list ?? []);
    if (!files.length) return;
    setBusy(true);
    setResults([]);
    setDone(0);
    setTotal(files.length);
    let i = 0;
    const worker = async () => {
      while (i < files.length) {
        const f = files[i++];
        let r: Result;
        try {
          r = await upload<Result>("/api/file-restore", f);
        } catch (e) {
          r = { name: f.name, status: "error", restored: 0, note: errMsg(e) };
        }
        setResults((x) => [...x, r]);
        setDone((n) => n + 1);
      }
    };
    await Promise.all(Array.from({ length: PARALLEL }, worker));
    setBusy(false);
    await missing.refetch();
    void qc.invalidateQueries({ queryKey: ["drawing-files"] });
  };

  const count = missing.data?.count ?? 0;
  if (!missing.isLoading && count === 0 && results.length === 0) return null;
  const restored = results.filter((r) => r.status === "restored").length;
  const rest = results.filter((r) => r.status !== "restored");

  return (
    <Card2 className="mb-4 p-5">
      <Advisory
        tone="amber"
        icon={AlertTriangle}
        title={`${count.toLocaleString()} drawing file${count === 1 ? " is" : "s are"} missing from the server`}
        className="mb-4"
      >
        The drawings are still in the portal, but their PDF files were removed
        from the server folder. Choose the original files (or the whole folder):
        each one is matched by file name and put back, so every drawing that
        uses it opens again. No need to re-enter anything.
      </Advisory>
      <div className="flex flex-wrap items-center gap-3">
        <input
          ref={fileRef}
          type="file"
          multiple
          className="hidden"
          onChange={(e) => {
            void run(e.target.files);
            e.target.value = "";
          }}
        />
        <input
          ref={dirRef}
          type="file"
          multiple
          className="hidden"
          {...({ webkitdirectory: "", directory: "" } as object)}
          onChange={(e) => {
            void run(e.target.files);
            e.target.value = "";
          }}
        />
        <Button
          type="button"
          disabled={busy}
          onClick={() => fileRef.current?.click()}
        >
          <Upload /> Choose files
        </Button>
        <Button
          type="button"
          variant="outline"
          disabled={busy}
          onClick={() => dirRef.current?.click()}
        >
          <FolderOpen /> Choose folder
        </Button>
        {busy && (
          <span className="flex items-center gap-2 text-sm text-muted-foreground">
            <Loader2 className="size-4 animate-spin" /> Restoring {done} /{" "}
            {total}
          </span>
        )}
        {!busy && results.length > 0 && (
          <span className="flex items-center gap-2 text-sm">
            <Check className="size-4 text-emerald-600" /> {restored} of{" "}
            {results.length} file
            {results.length === 1 ? "" : "s"} restored
          </span>
        )}
      </div>
      {rest.length > 0 && !busy && (
        <ul className="mt-4 max-h-60 space-y-1 overflow-auto text-sm">
          {rest.slice(0, 200).map((r, i) => (
            <li key={i} className="flex gap-2">
              <span className="truncate font-medium" title={r.name}>
                {r.name}
              </span>
              <span className="text-muted-foreground">{r.note}</span>
            </li>
          ))}
        </ul>
      )}
      {count > 0 && !busy && (
        <details className="mt-4 text-sm">
          <summary className="cursor-pointer text-muted-foreground">
            Show missing file names
          </summary>
          <ul className="mt-2 max-h-60 space-y-1 overflow-auto">
            {missing.data?.items.map((m) => (
              <li key={m.id} className="flex gap-2">
                <span className="truncate font-medium" title={m.name}>
                  {m.name}
                </span>
                <span className="text-muted-foreground">
                  {m.drawings.join(", ")}
                </span>
              </li>
            ))}
          </ul>
        </details>
      )}
    </Card2>
  );
}