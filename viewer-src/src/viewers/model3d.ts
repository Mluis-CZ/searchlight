import * as THREE from 'three';
import { OrbitControls } from 'three/addons/controls/OrbitControls.js';
import { STLLoader } from 'three/addons/loaders/STLLoader.js';
import { OBJLoader } from 'three/addons/loaders/OBJLoader.js';
import { GLTFLoader } from 'three/addons/loaders/GLTFLoader.js';
import { ThreeMFLoader } from 'three/addons/loaders/3MFLoader.js';
import { PLYLoader } from 'three/addons/loaders/PLYLoader.js';
import { FBXLoader } from 'three/addons/loaders/FBXLoader.js';
import { button, fetchBytes, toArrayBuffer } from '../fetchFile';
import { Superseded, type Viewer, type ViewerContext } from '../types';

const CAD_GREY = 0xb8bec6;
/** Formats exported from CAD tools are Z-up; three.js is Y-up. */
const Z_UP = new Set(['.stl', '.step', '.stp', '.iges', '.igs', '.ply']);

/** Mesh as the occt-warm-worker returns it (transferred typed arrays). */
interface OcctMesh {
  name?: string;
  color?: [number, number, number] | null;
  position: Float32Array;
  normal: Float32Array | null;
  index: Uint32Array;
}

/** After reading a STEP this big the worker is replaced, so OpenCascade's grown heap is freed. */
const RECYCLE_OCCT_AFTER_BYTES = 64 * 1024 * 1024;

/** One renderer for the window's lifetime; each file replaces the model and is disposed. */
export class Model3DViewer implements Viewer {
  readonly root = document.createElement('div');
  private renderer: THREE.WebGLRenderer | null = null;
  private readonly scene = new THREE.Scene();
  private readonly camera = new THREE.PerspectiveCamera(45, 1, 0.01, 1000);
  private controls: OrbitControls | null = null;
  private model: THREE.Object3D | null = null;
  private grid: THREE.GridHelper | null = null;
  private worker: Worker | null = null;
  private workerReady: Promise<Worker> | null = null;
  private occtRequest = 0;
  private wireframe = false;
  private showGrid = true;
  private theme: 'light' | 'dark' = 'dark';

  constructor() {
    this.root.className = 'viewer model3d';
    this.scene.add(new THREE.HemisphereLight(0xffffff, 0x8d8d8d, 1.6));
    const key = new THREE.DirectionalLight(0xffffff, 2.2);
    key.position.set(1, 2, 3);
    this.camera.add(key); // light follows the camera, so the side you look at is lit
    this.scene.add(this.camera);
  }

  async show(ctx: ViewerContext): Promise<void> {
    this.ensureRenderer();
    this.applyTheme(ctx.msg.theme);
    const ext = ctx.msg.ext.toLowerCase();
    const { bytes } = await fetchBytes(ctx);
    if (!ctx.isCurrent()) throw new Superseded();
    ctx.mark('fetched');
    ctx.progress(99);

    const object = await this.parse(ext, bytes, ctx);
    if (!ctx.isCurrent()) { disposeObject(object); throw new Superseded(); }
    ctx.mark('parsed');
    if (Z_UP.has(ext)) object.rotation.x = -Math.PI / 2;

    let meshes = 0;
    object.traverse((o) => {
      if ((o as THREE.Mesh).isMesh) {
        meshes++;
        const mesh = o as THREE.Mesh;
        if (!mesh.geometry.getAttribute('normal')) mesh.geometry.computeVertexNormals();
      }
    });
    if (meshes === 0 && !hasPoints(object)) throw new Error('The file contains no geometry');

    this.model = object;
    this.scene.add(object);
    this.setWireframe(this.wireframe);

    button(ctx.toolbar, ctx.t('Fit'), () => this.fit());
    const wire = button(ctx.toolbar, ctx.t('Wireframe'), () => {
      this.setWireframe(!this.wireframe);
      wire.setAttribute('aria-pressed', String(this.wireframe));
    }, this.wireframe);
    const grid = button(ctx.toolbar, ctx.t('Grid'), () => {
      this.showGrid = !this.showGrid;
      if (this.grid) this.grid.visible = this.showGrid;
      grid.setAttribute('aria-pressed', String(this.showGrid));
      this.render();
    }, this.showGrid);

    this.fit();
    ctx.mark('rendered');
  }

  clear(): void {
    // The OpenCascade worker stays warm; an unfinished read is stopped through ctx.signal.
    if (this.model) {
      this.scene.remove(this.model);
      disposeObject(this.model);
      this.model = null;
    }
    if (this.grid) {
      this.scene.remove(this.grid);
      this.grid.geometry.dispose();
      (this.grid.material as THREE.Material).dispose();
      this.grid = null;
    }
    this.render();
  }

  applyTheme(theme: 'light' | 'dark'): void {
    this.theme = theme;
    this.scene.background = new THREE.Color(theme === 'dark' ? 0x1c1c1c : 0xf3f3f3);
    this.render();
  }

  private ensureRenderer(): void {
    if (this.renderer) return;
    const renderer = new THREE.WebGLRenderer({ antialias: true, preserveDrawingBuffer: false });
    renderer.setPixelRatio(window.devicePixelRatio);
    this.root.append(renderer.domElement);
    this.renderer = renderer;
    const controls = new OrbitControls(this.camera, renderer.domElement);
    controls.screenSpacePanning = true;
    controls.addEventListener('change', () => this.render());
    this.controls = controls;
    new ResizeObserver(() => this.resize()).observe(this.root);
    this.resize();
  }

  private resize(): void {
    if (!this.renderer) return;
    const w = Math.max(1, this.root.clientWidth), h = Math.max(1, this.root.clientHeight);
    this.renderer.setSize(w, h, true);
    this.camera.aspect = w / h;
    this.camera.updateProjectionMatrix();
    this.render();
  }

  private render(): void {
    this.renderer?.render(this.scene, this.camera);
  }

  private fit(): void {
    if (!this.model || !this.controls) return;
    this.model.updateMatrixWorld(true);
    const box = new THREE.Box3().setFromObject(this.model);
    if (box.isEmpty()) return;
    const size = box.getSize(new THREE.Vector3());
    const center = box.getCenter(new THREE.Vector3());
    const radius = Math.max(size.length() / 2, 1e-6);
    const distance = radius / Math.sin(THREE.MathUtils.degToRad(this.camera.fov / 2));
    const direction = new THREE.Vector3(1, 0.75, 1.25).normalize();
    this.camera.position.copy(center).addScaledVector(direction, distance * 1.05);
    this.camera.near = distance / 1000;
    this.camera.far = distance * 100;
    this.camera.updateProjectionMatrix();
    this.controls.target.copy(center);
    this.controls.update();

    if (this.grid) {
      this.scene.remove(this.grid);
      this.grid.geometry.dispose();
      (this.grid.material as THREE.Material).dispose();
    }
    const span = niceSpan(Math.max(size.x, size.z) * 2);
    const dark = this.theme === 'dark';
    this.grid = new THREE.GridHelper(span, 20, dark ? 0x5a5a5a : 0xa0a0a0, dark ? 0x333333 : 0xd6d6d6);
    this.grid.position.set(center.x, box.min.y, center.z);
    this.grid.visible = this.showGrid;
    this.scene.add(this.grid);
    this.render();
  }

  private setWireframe(on: boolean): void {
    this.wireframe = on;
    this.model?.traverse((o) => {
      const material = (o as THREE.Mesh).material;
      for (const m of Array.isArray(material) ? material : material ? [material] : []) {
        if ('wireframe' in m) (m as THREE.MeshStandardMaterial).wireframe = on;
      }
    });
    this.render();
  }

  private async parse(ext: string, bytes: Uint8Array, ctx: ViewerContext): Promise<THREE.Object3D> {
    const buffer = toArrayBuffer(bytes);
    switch (ext) {
      case '.stl': {
        const geometry = new STLLoader().parse(buffer);
        // Many exporters write "facet normal 0 0 0": always derive (flat) normals from the faces.
        geometry.computeVertexNormals();
        const vertexColors = !!geometry.getAttribute('color');
        return new THREE.Mesh(geometry, cadMaterial(vertexColors));
      }
      case '.obj':
        return withDefaultMaterial(new OBJLoader().parse(new TextDecoder().decode(bytes)));
      case '.gltf':
      case '.glb':
        // External .bin/texture files of a .gltf can't be reached (only this one file is served).
        return (await new GLTFLoader().parseAsync(buffer, '')).scene;
      case '.3mf':
        return new ThreeMFLoader().parse(buffer);
      case '.ply': {
        const geometry = new PLYLoader().parse(buffer);
        const vertexColors = !!geometry.getAttribute('color');
        if (!geometry.index && geometry.getAttribute('position').count % 3 !== 0) {
          return new THREE.Points(geometry, new THREE.PointsMaterial({ size: 0.01, sizeAttenuation: true, vertexColors }));
        }
        return new THREE.Mesh(geometry, cadMaterial(vertexColors));
      }
      case '.fbx':
        return new FBXLoader().parse(buffer, '');
      case '.step':
      case '.stp':
        return this.parseOcct('step', bytes, ctx);
      case '.iges':
      case '.igs':
        return this.parseOcct('iges', bytes, ctx);
      default:
        throw new Error(`Unsupported 3D format ${ext}`);
    }
  }

  /** Starts the STEP/IGES worker and loads OpenCascade before the first STEP is asked for. */
  warm(): void {
    void this.occtWorker().catch(() => { /* the next STEP retries */ });
  }

  /** The OpenCascade worker, kept between files; recreated only after a cancel or a crash. */
  private occtWorker(): Promise<Worker> {
    if (this.workerReady) return this.workerReady;
    const worker = new Worker('./workers/occt-warm-worker.js');
    this.worker = worker;
    this.workerReady = new Promise<Worker>((resolve, reject) => {
      worker.onmessage = (e: MessageEvent<{ type?: string; success: boolean; error?: string }>) => {
        if (e.data?.type !== 'warm') return;
        if (e.data.success) resolve(worker);
        else { this.dropWorker(worker); reject(new Error(e.data.error || 'STEP/IGES reader failed to start')); }
      };
      worker.onerror = (e) => { this.dropWorker(worker); reject(new Error(e.message || 'STEP/IGES reader failed to start')); };
    });
    worker.postMessage({ id: 0, type: 'warm' });
    return this.workerReady;
  }

  private dropWorker(worker: Worker): void {
    worker.terminate();
    if (this.worker === worker) { this.worker = null; this.workerReady = null; }
  }

  /** STEP/IGES are tessellated by OpenCascade (wasm) in a worker so the page stays responsive. */
  private async parseOcct(format: 'step' | 'iges', bytes: Uint8Array, ctx: ViewerContext): Promise<THREE.Object3D> {
    const worker = await this.occtWorker();
    if (!ctx.isCurrent()) throw new Superseded();
    ctx.mark('reader ready');
    const id = ++this.occtRequest;
    return new Promise<THREE.Object3D>((resolve, reject) => {
      let settled = false;
      const onAbort = () => {
        if (settled) return;
        settled = true;
        // The wasm can't be interrupted: a cancelled read costs a fresh worker (warmed again).
        this.dropWorker(worker);
        this.warm();
        reject(new Superseded());
      };
      ctx.signal.addEventListener('abort', onAbort, { once: true });
      worker.onerror = (e) => {
        if (settled) return;
        settled = true;
        this.dropWorker(worker);
        reject(new Error(e.message || 'STEP/IGES reader failed'));
      };
      worker.onmessage = (e: MessageEvent<{ id: number; success: boolean; meshes?: OcctMesh[]; error?: string }>) => {
        if (e.data?.id !== id || settled) return;
        settled = true;
        ctx.signal.removeEventListener('abort', onAbort);
        const result = e.data;
        if (!result.success || !result.meshes) {
          // A failed read may leave OpenCascade in a bad state: start clean next time.
          this.dropWorker(worker);
          reject(new Error('The file could not be read'));
          return;
        }
        if (bytes.byteLength >= RECYCLE_OCCT_AFTER_BYTES) this.dropWorker(worker); // give the big heap back
        const group = new THREE.Group();
        for (const m of result.meshes) {
          const geometry = new THREE.BufferGeometry();
          geometry.setAttribute('position', new THREE.BufferAttribute(m.position, 3));
          if (m.normal) geometry.setAttribute('normal', new THREE.BufferAttribute(m.normal, 3));
          geometry.setIndex(new THREE.BufferAttribute(m.index, 1));
          if (!geometry.getAttribute('normal')) geometry.computeVertexNormals();
          const material = cadMaterial(false);
          // Black usually means "no colour set" in IGES: keep the neutral CAD grey.
          if (m.color && m.color[0] + m.color[1] + m.color[2] > 0.02) {
            material.color.setRGB(m.color[0], m.color[1], m.color[2], THREE.SRGBColorSpace);
          }
          const mesh = new THREE.Mesh(geometry, material);
          mesh.name = m.name ?? '';
          group.add(mesh);
        }
        resolve(group);
      };
      // The buffer is transferred: the worker owns it from here.
      const copy = bytes.slice();
      worker.postMessage({ id, type: 'read', format, buffer: copy.buffer, params: null }, [copy.buffer]);
    });
  }
}

function cadMaterial(vertexColors: boolean): THREE.MeshStandardMaterial {
  return new THREE.MeshStandardMaterial({
    color: vertexColors ? 0xffffff : CAD_GREY,
    vertexColors,
    metalness: 0.15,
    roughness: 0.55,
    side: THREE.DoubleSide,
  });
}

function withDefaultMaterial(object: THREE.Object3D): THREE.Object3D {
  object.traverse((o) => {
    const mesh = o as THREE.Mesh;
    if (mesh.isMesh) {
      const material = mesh.material as THREE.Material & { color?: THREE.Color };
      // OBJ without an .mtl gets a flat white material: use the CAD grey instead.
      if (!Array.isArray(mesh.material) && material.color?.getHex() === 0xffffff) {
        material.dispose();
        mesh.material = cadMaterial(!!mesh.geometry.getAttribute('color'));
      }
    }
  });
  return object;
}

function hasPoints(object: THREE.Object3D): boolean {
  let found = false;
  object.traverse((o) => { if ((o as THREE.Points).isPoints) found = true; });
  return found;
}

function niceSpan(value: number): number {
  if (!(value > 0)) return 10;
  const pow = Math.pow(10, Math.floor(Math.log10(value)));
  return Math.ceil(value / pow) * pow;
}

function disposeObject(object: THREE.Object3D): void {
  object.traverse((o) => {
    const mesh = o as THREE.Mesh;
    mesh.geometry?.dispose();
    const material = mesh.material;
    for (const m of Array.isArray(material) ? material : material ? [material] : []) {
      for (const value of Object.values(m)) {
        if (value && (value as THREE.Texture).isTexture) (value as THREE.Texture).dispose();
      }
      m.dispose();
    }
  });
}
