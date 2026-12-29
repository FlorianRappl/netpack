import * as THREE from "three";
import { OrbitControls } from "three/examples/jsm/controls/OrbitControls.js";

const scene = new THREE.Scene();
const mesh = new THREE.Mesh(new THREE.BoxGeometry(1, 2, 3), new THREE.MeshBasicMaterial({ color: 0xff0000 }));
mesh.position.set(1, 0, 0);
mesh.rotation.y = Math.PI / 2;
scene.add(mesh);
scene.updateMatrixWorld();
const size = new THREE.Box3().setFromObject(scene).getSize(new THREE.Vector3());
const [hit] = new THREE.Raycaster(new THREE.Vector3(1, 0, 10), new THREE.Vector3(0, 0, -1)).intersectObject(mesh);
console.log(size.toArray().map((m) => m.toFixed(2)).join(), hit.distance.toFixed(2), mesh.material.color.getHexString(), typeof OrbitControls);
