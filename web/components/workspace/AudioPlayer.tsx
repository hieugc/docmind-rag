"use client";

import { useEffect, useRef, useState } from "react";
import { AudioLines, Pause, Play } from "lucide-react";
import { API_URL } from "./api";
import type { AudioOverview } from "./types";

export function AudioPlayer({ overview }: { overview: AudioOverview }) {
  const [active, setActive] = useState(0);
  const [playing, setPlaying] = useState(false);
  const [rate, setRate] = useState(1);
  const speechGeneration = useRef(0);
  const audio = useRef<HTMLAudioElement>(null);
  const hasClips = overview.script.some((turn) => turn.audioUrl);
  const turn = overview.script[active];

  useEffect(() => () => {
    if (!hasClips && "speechSynthesis" in window) window.speechSynthesis.cancel();
  }, [hasClips]);

  function playSpeech(index: number) {
    if (!("speechSynthesis" in window)) return;
    const generation = ++speechGeneration.current;
    window.speechSynthesis.cancel();
    function speak(position: number) {
      if (generation !== speechGeneration.current) return;
      const line = overview.script[position];
      if (!line) { setPlaying(false); return; }
      const utterance = new SpeechSynthesisUtterance(line.text);
      const voices = window.speechSynthesis.getVoices().filter((voice) => voice.lang.startsWith("en"));
      const voice = voices[line.speaker.toLowerCase() === "maya" ? 1 : 0];
      if (voice) utterance.voice = voice;
      utterance.pitch = line.speaker.toLowerCase() === "maya" ? 1.15 : 0.9;
      utterance.rate = rate;
      utterance.onstart = () => { setActive(position); setPlaying(true); };
      utterance.onend = () => speak(position + 1);
      utterance.onerror = () => { if (generation === speechGeneration.current) setPlaying(false); };
      window.speechSynthesis.speak(utterance);
    }
    speak(index);
  }

  function seek(index: number) {
    setActive(index);
    if (hasClips) {
      const path = overview.script[index]?.audioUrl;
      if (path && audio.current) {
        audio.current.src = `${API_URL}${path}`;
        audio.current.playbackRate = rate;
        void audio.current.play().catch(() => setPlaying(false));
      }
    } else {
      playSpeech(index);
    }
  }

  return (
    <section aria-label="Audio overview" className="ws-card min-w-0 p-3">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <h2 className="max-w-48 text-sm font-medium">{overview.title}</h2>
        <span className="rounded bg-ws-hover px-1.5 py-1 font-mono text-[10px] text-ws-muted">{hasClips ? "OpenAI TTS · MP3" : "Web Speech"}</span>
      </div>
      {!hasClips && (
        <p role="status" className="mt-2 rounded-lg border border-amber-500/35 bg-amber-500/10 px-2.5 py-1.5 text-[11px] text-tone-amber">
          {overview.fallbackReason ?? "OpenAI TTS unavailable — switched cleanly to browser Web Speech."}
        </p>
      )}
      {hasClips ? (
        <audio controls crossOrigin="use-credentials" aria-label="Play the current speaker" className="mt-2 w-full max-w-full"
          ref={audio} src={turn?.audioUrl ? `${API_URL}${turn.audioUrl}` : undefined}
          onPlay={() => setPlaying(true)} onPause={() => setPlaying(false)}
          onEnded={() => active + 1 < overview.script.length ? seek(active + 1) : setPlaying(false)}
          onLoadedMetadata={() => { if (audio.current) audio.current.playbackRate = rate; }} />
      ) : (
        <div className="mt-2 flex items-center gap-2 rounded-lg border border-ws-line bg-background px-2 py-1.5">
          <button type="button" aria-label={playing ? "Pause overview" : "Play overview"} className="ws-button ws-primary rounded-full px-2"
            onClick={() => {
              if (playing && "speechSynthesis" in window) { speechGeneration.current++; window.speechSynthesis.cancel(); setPlaying(false); }
              else seek(active);
            }}>{playing ? <Pause size={14} /> : <Play size={14} />}</button>
          <AudioLines size={20} className="text-tone-indigo" />
          <span className="text-[11px] tabular-nums text-ws-muted">{active + 1} / {overview.script.length}</span>
        </div>
      )}
      <label className="mt-2 flex items-center justify-end gap-1.5 text-[11px] text-ws-muted">
        Speed
        <select aria-label="Audio speed" className="rounded border border-ws-line bg-background p-1" value={rate}
          onChange={(event) => {
            const speed = Number(event.target.value);
            setRate(speed);
            if (audio.current) audio.current.playbackRate = speed;
          }}><option value={0.8}>0.8×</option><option value={1}>1×</option><option value={1.2}>1.2×</option><option value={1.5}>1.5×</option></select>
      </label>
      <div className="mt-2 max-h-64 space-y-1 overflow-y-auto">
        {overview.script.map((line, index) => (
          <button type="button" key={index} aria-current={active === index ? "step" : undefined} onClick={() => seek(index)}
            className={`block w-full break-words rounded-lg border p-2 text-left text-xs ${active === index ? "border-indigo-500 bg-indigo-500/15" : "border-transparent hover:bg-ws-hover"}`}>
            <span className="mb-1 flex justify-between text-[11px] text-ws-muted"><span>{line.speaker}{active === index && playing ? " · Speaking" : ""}</span><span className="tabular-nums">{index + 1}</span></span>
            {line.text}
          </button>
        ))}
      </div>
    </section>
  );
}
