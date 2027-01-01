import { afterEach, describe, expect, test, vi } from "vitest";

function mockCanvasContext() {
  const ctx = {
    imageSmoothingEnabled: false,
    imageSmoothingQuality: "low" as ImageSmoothingQuality,
    fillStyle: "",
    font: "",
    textAlign: "start" as CanvasTextAlign,
    textBaseline: "alphabetic" as CanvasTextBaseline,
    drawImage: vi.fn(),
    beginPath: vi.fn(),
    moveTo: vi.fn(),
    arcTo: vi.fn(),
    closePath: vi.fn(),
    arc: vi.fn(),
    fill: vi.fn(),
    fillText: vi.fn(),
  };
  vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockReturnValue(ctx as unknown as CanvasRenderingContext2D);
  vi.spyOn(HTMLCanvasElement.prototype, "toDataURL").mockReturnValue("data:image/png;base64,iVBORw0KGgo=");
  return ctx;
}

class FakeImage {
  static instances: FakeImage[] = [];
  src = "";
  onload: (() => void) | null = null;
  onerror: (() => void) | null = null;
  constructor() {
    FakeImage.instances.push(this);
  }
}

describe("setBadge", () => {
  afterEach(() => {
    FakeImage.instances = [];
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    vi.resetModules();
  });

  test("clears the badge synchronously when count is 0", async () => {
    const { setBadge } = await import("./desktop.ts");
    const desktop = { setBadge: vi.fn() };
    setBadge(desktop, 0);
    expect(desktop.setBadge).toHaveBeenCalledExactlyOnceWith(0, "", "");
  });

  test("composites /icon-192.png onto a 128x128 canvas and caches the loaded image", async () => {
    vi.stubGlobal("Image", FakeImage);
    const ctx = mockCanvasContext();
    const { setBadge } = await import("./desktop.ts");
    const desktop = { setBadge: vi.fn() };

    setBadge(desktop, 3);
    expect(FakeImage.instances).toHaveLength(1);
    expect(FakeImage.instances[0]!.src).toBe("/icon-192.png");
    expect(desktop.setBadge).not.toHaveBeenCalled();

    FakeImage.instances[0]!.onload?.();
    await Promise.resolve();

    expect(ctx.drawImage).toHaveBeenCalledWith(FakeImage.instances[0], 0, 0, 128, 128);
    expect(ctx.fillText).toHaveBeenCalledWith("3", expect.any(Number), expect.any(Number));
    expect(desktop.setBadge).toHaveBeenCalledWith(3, "data:image/png;base64,iVBORw0KGgo=", expect.stringContaining("3"));

    // Second call uses the cached image synchronously without creating another Image
    setBadge(desktop, 12);
    expect(FakeImage.instances).toHaveLength(1);
    expect(ctx.fillText).toHaveBeenLastCalledWith("9+", expect.any(Number), expect.any(Number));
    expect(desktop.setBadge).toHaveBeenLastCalledWith(12, "data:image/png;base64,iVBORw0KGgo=", expect.stringContaining("12"));
  });

  test("ignores a stale async image load if count resets to 0 before onload fires", async () => {
    vi.stubGlobal("Image", FakeImage);
    mockCanvasContext();
    const { setBadge } = await import("./desktop.ts");
    const desktop = { setBadge: vi.fn() };

    setBadge(desktop, 5);
    setBadge(desktop, 0);
    expect(desktop.setBadge).toHaveBeenCalledExactlyOnceWith(0, "", "");

    FakeImage.instances[0]!.onload?.();
    await Promise.resolve();

    expect(desktop.setBadge).toHaveBeenCalledExactlyOnceWith(0, "", "");
  });

  test("draws a fallback dark tile if /icon-192.png fails to load", async () => {
    vi.stubGlobal("Image", FakeImage);
    const ctx = mockCanvasContext();
    const { setBadge } = await import("./desktop.ts");
    const desktop = { setBadge: vi.fn() };

    setBadge(desktop, 2);
    FakeImage.instances[0]!.onerror?.();
    await Promise.resolve();

    expect(ctx.drawImage).not.toHaveBeenCalled();
    expect(ctx.arcTo).toHaveBeenCalled();
    expect(desktop.setBadge).toHaveBeenCalledWith(2, "data:image/png;base64,iVBORw0KGgo=", expect.stringContaining("2"));
  });

  test("bails out cleanly when canvas 2d context is unavailable", async () => {
    vi.stubGlobal("Image", FakeImage);
    vi.spyOn(HTMLCanvasElement.prototype, "getContext").mockReturnValue(null);
    const { setBadge } = await import("./desktop.ts");
    const desktop = { setBadge: vi.fn() };

    setBadge(desktop, 4);
    FakeImage.instances[0]!.onload?.();
    await Promise.resolve();

    expect(desktop.setBadge).not.toHaveBeenCalled();
  });
});
