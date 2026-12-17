import { useCallback, useLayoutEffect, useMemo, useRef, useState } from 'react';

import { anchoredMappingScrollTop, mappingRowWindow } from './mappingPreviewRows';
import type { MappingRowPosition } from './mappingPreviewRows';

const initialViewport = { width: 0, height: 0, padding: 0, rem: 16 };

export function useMappingViewport(port: HTMLElement | null) {
  const [viewport, setViewport] = useState(initialViewport);
  useLayoutEffect(() => {
    if (!port) return;
    function measure() {
      if (!port) return;
      const style = getComputedStyle(port);
      const width = port.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
      const height = port.clientHeight;
      const padding = parseFloat(style.paddingTop);
      const rem = parseFloat(getComputedStyle(document.documentElement).fontSize);
      setViewport(previous => previous.width === width && previous.height === height &&
        previous.padding === padding && previous.rem === rem ? previous : { width, height, padding, rem });
    }
    measure();
    const observer = new ResizeObserver(measure);
    observer.observe(port);
    return () => observer.disconnect();
  }, [port]);
  return viewport;
}

export function useMappingPreviewWindow(port: HTMLElement | null, rows: MappingRowPosition[],
  viewport: ReturnType<typeof useMappingViewport>, columns: number) {
  const measurementKey = `${viewport.width}:${columns}`;
  const [measured, setMeasured] = useState(() => ({ key: '', heights: new Map<string, number>() }));
  const [window, setWindow] = useState({ start: 0, end: 0 });
  const observer = useRef<ResizeObserver | null>(null);
  const lastScroll = useRef(0);
  const previousLayout = useRef<{ port: HTMLElement; rows: MappingRowPosition[]; offsets: number[] }>(null);
  const offsets = useMemo(() => {
    const heights = measured.key === measurementKey ? measured.heights : undefined;
    const result = [0];
    for (const row of rows) result.push(result.at(-1)! + (heights?.get(row.key) ?? row.estimatedHeight) + row.gap);
    return result;
  }, [rows, measured, measurementKey]);

  useLayoutEffect(() => {
    if (!port) return;
    const resize = new ResizeObserver(entries => {
      const sizes = entries.map(({ target, borderBoxSize }) => [(target as HTMLElement).dataset.mappingRow!,
        Math.ceil(borderBoxSize?.[0]?.blockSize ?? target.getBoundingClientRect().height)] as const);
      setMeasured(previous => {
        const heights = previous.key === measurementKey ? previous.heights : new Map<string, number>();
        if (!sizes.some(([key, height]) => heights.get(key) !== height)) return previous;
        const next = new Map(heights);
        for (const [key, height] of sizes) next.set(key, height);
        return { key: measurementKey, heights: next };
      });
    });
    observer.current = resize;
    for (const row of port.querySelectorAll('[data-mapping-row]')) resize.observe(row);
    return () => { observer.current = null; resize.disconnect(); };
  }, [port, measurementKey]);

  const measureRow = useCallback((element: HTMLDivElement | null) => {
    if (!element) return;
    observer.current?.observe(element);
    return () => observer.current?.unobserve(element);
  }, []);

  const updateWindow = useCallback((scrollTop: number) => {
    lastScroll.current = scrollTop;
    const next = mappingRowWindow(offsets, scrollTop - viewport.padding, viewport.height);
    setWindow(current => current.start === next.start && current.end === next.end ? current : next);
  }, [offsets, viewport.height, viewport.padding]);

  const jumpTo = useCallback((top: number) => {
    if (!port) return;
    if (Math.abs(port.scrollTop - top) > 1) port.scrollTop = top;
    updateWindow(port.scrollTop);
  }, [port, updateWindow]);

  useLayoutEffect(() => {
    if (!port) return;
    const previous = previousLayout.current;
    if (previous?.port === port && previous.offsets !== offsets) {
      // Keep the visible row anchored when measurements or a newly loaded file change heights above it.
      const top = anchoredMappingScrollTop(previous, { rows, offsets }, lastScroll.current);
      if (Math.abs(port.scrollTop - top) > 1) port.scrollTop = top;
    }
    previousLayout.current = { port, rows, offsets };
    let frame = 0;
    function scroll() {
      if (!port) return;
      lastScroll.current = port.scrollTop;
      if (!frame) frame = requestAnimationFrame(() => { frame = 0; updateWindow(port.scrollTop); });
    }
    updateWindow(port.scrollTop);
    port.addEventListener('scroll', scroll, { passive: true });
    return () => { cancelAnimationFrame(frame); port.removeEventListener('scroll', scroll); };
  }, [port, rows, offsets, updateWindow]);

  return { offsets, start: window.start, end: window.end, measureRow, jumpTo };
}
