"""Render an isolated, static mesh study without saving modifications to the scene."""
import argparse
import math
import sys
from pathlib import Path
import bpy
from mathutils import Vector

p = argparse.ArgumentParser()
p.add_argument("output", type=Path)
p.add_argument("--size", type=int, default=720)
p.add_argument("--views", type=int, default=4)
p.add_argument("--samples", type=int, default=64)
a = p.parse_args(sys.argv[sys.argv.index("--")+1:])
if not bpy.app.background or not 128 <= a.size <= 4096 or not 1 <= a.views <= 72 or not 1 <= a.samples <= 512:
    p.error("use background mode, size 128..4096, views 1..72 and samples 1..512")
deps = bpy.context.evaluated_depsgraph_get()
objects = [obj.evaluated_get(deps) for obj in bpy.context.view_layer.objects
           if obj.type == "MESH" and obj.visible_get() and not obj.hide_render]
points = [obj.matrix_world @ Vector(corner) for obj in objects for corner in obj.bound_box]
if not points:
    p.error("no visible mesh")
lo, hi = [Vector([op(axis) for axis in zip(*points)]) for op in (min, max)]
c, d = (lo+hi)*.5, (hi-lo).length
if d < 1e-6:
    p.error("zero extent")
out = a.output.resolve()
out.mkdir(parents=True, exist_ok=False)
# A separate scene avoids the input scene's lighting, compositing and output nodes.
s = bpy.data.scenes.new("Study")
for obj in objects:
    mesh = bpy.data.meshes.new_from_object(obj, depsgraph=deps)
    copy = bpy.data.objects.new(obj.name, mesh)
    copy.matrix_world = obj.matrix_world
    s.collection.objects.link(copy)
s.world = bpy.data.worlds.new("Soft sky")
s.world.use_nodes = True
s.world.node_tree.nodes["Background"].inputs[0].default_value = (.52, .58, .65, 1)
s.render.engine = "CYCLES"
s.cycles.device = "CPU"
s.cycles.samples = a.samples
s.cycles.use_denoising = False
s.render.resolution_x = s.render.resolution_y = a.size
s.render.resolution_percentage = 100
s.render.image_settings.file_format = "PNG"
s.render.film_transparent = True
s.render.image_settings.color_mode = "RGBA"


def place(data, direction):
    obj = bpy.data.objects.new(data.name, data)
    s.collection.objects.link(obj)
    obj.location = c + Vector(direction)*d
    obj.rotation_euler = (c-obj.location).to_track_quat("-Z", "Y").to_euler()
    return obj


for direction, power in [((-1, -1.3, 1.8), 95), ((1.3, -.7, .6), 42), ((.2, 1.4, 1.4), 78)]:
    light = bpy.data.lights.new("Softbox", "AREA")
    light.energy, light.size = power*d*d, d
    place(light, direction)
camera = bpy.data.cameras.new("Ortho")
camera.type = "ORTHO"
camera.ortho_scale = 1.08*d
camera.clip_start, camera.clip_end = .01*d, 10*d
s.camera = place(camera, (0, -2, .65))
for i in range(a.views):
    theta = math.radians(26)+2*math.pi*i/a.views
    s.camera.location = c + Vector((2*math.sin(theta), -2*math.cos(theta), .65))*d
    s.camera.rotation_euler = (c-s.camera.location).to_track_quat("-Z", "Y").to_euler()
    s.render.filepath = str(out/f"view_{i:03}.png")
    bpy.ops.render.render(scene=s.name, write_still=True)
