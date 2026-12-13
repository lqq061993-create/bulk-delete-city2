"""Generate an editable metric bus shelter study in an empty Blender process."""
import argparse
import math
import sys
from pathlib import Path
import bpy

p = argparse.ArgumentParser()
p.add_argument("output", type=Path)
p.add_argument("--width", type=float, default=4.0)
args = p.parse_args(sys.argv[sys.argv.index("--")+1:])
w = args.width
if not 3 <= w <= 8:
    p.error("width must be 3 to 8 metres")
if bpy.data.filepath or not bpy.app.background:
    p.error("run in a fresh background Blender process")
out = args.output.resolve()
out.mkdir(parents=True, exist_ok=False)
bpy.ops.wm.read_factory_settings(use_empty=True)
scene = bpy.context.scene
scene.unit_settings.system = "METRIC"


def material(name, rgb, metal=0.0, rough=.46):
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    mat.diffuse_color = (*rgb, 1)
    shader = mat.node_tree.nodes.get("Principled BSDF")
    shader.inputs["Base Color"].default_value = mat.diffuse_color
    shader.inputs["Metallic"].default_value = metal
    shader.inputs["Roughness"].default_value = rough
    return mat


def box(name, size, xyz, mat, bevel=.008):
    bpy.ops.mesh.primitive_cube_add(size=1, location=xyz)
    obj = bpy.context.object
    obj.name = name
    obj.dimensions = size
    bpy.ops.object.transform_apply(location=False, rotation=False, scale=True)
    obj.data.materials.append(mat)
    if bevel:
        mod = obj.modifiers.new("Edge radius", "BEVEL")
        mod.width = min(bevel, min(size)*.22)
        mod.segments = 2
        mod.harden_normals = True
    return obj


frame = material("Powder coat", (.024, .065, .078), .35)
accent = material("Jade enamel", (.012, .44, .32), .18)
seat = material("Oiled timber", (.58, .25, .072))
trim = material("Ivory", (.87, .86, .72))
panel = material("Screen", (.085, .18, .21))
box("Canopy", (w, 1.72, .14), (0, 0, 2.55), frame, .03)
box("Fascia", (w-.06, .032, .077), (0, -.866, 2.55), accent)
box("Soffit", (w-.18, 1.52, .04), (0, 0, 2.46), trim)
bays = math.ceil((w-.4)/2)
pitch = (w-.4)/bays
for i in range(bays+1):
    x = .2-w/2+i*pitch
    box("Post", (.094, .105, 2.44), (x, .65, 1.22), frame)
    box("Shoe", (.19, .20, .06), (x, .65, .03), frame)
    box("Bearer", (.09, 1.41, .09), (x, 0, 2.395), frame)
    if i < bays:
        for z in (.22, 1.02, 2.23):
            box("Rail", (pitch-.094, .054, .052), (x+pitch/2, .65, z), frame)
        for k in range(8):
            box("Louvre", ((pitch-.1)/9, .028, .745),
                (x+.05+(k+.5)*(pitch-.1)/8, .65, .62), panel)
length = min(2.4, w-1.55)
center = -.41
for x in (center-length*.38, center+length*.38):
    box("Bench base", (.072, .40, .42), (x, .28, .21), frame)
    box("Back post", (.07, .055, .55), (x, .512, .655), frame)
for k in range(4):
    box("Seat slat", (length, .10, .042), (center, .105+.112*k, .441), seat)
for z in (.675, .806):
    box("Back slat", (length, .042, .115), (center, .461, z), seat)
x = w/2-.62
box("Route case", (.68, .09, 1.05), (x, .53, 1.55), frame)
box("Route face", (.60, .018, .97), (x, .48, 1.55), trim)
box("Route header", (.6, .012, .16), (x, .466, 1.955), accent)
for k in range(6):
    box("Route stop", (.046, .012, .046), (x-.218, .466, 1.78-k*.115), accent)
    box("Label placeholder", (.34-.045*(k%3), .01, .018), (x+.022, .466, 1.78-k*.115), frame)
bpy.ops.object.select_all(action="SELECT")
bpy.ops.object.empty_add(type="PLAIN_AXES", location=(0, 0, 0))
root = bpy.context.object
root.name = "Shelter_root"
for obj in scene.objects:
    if obj.type == "MESH":
        obj.parent = root
bpy.ops.wm.save_as_mainfile(filepath=str(out/"shelter.blend"))
bpy.ops.export_scene.gltf(filepath=str(out/"shelter.glb"), export_format="GLB", export_apply=True)
bpy.ops.export_scene.fbx(filepath=str(out/"shelter.fbx"), object_types={"MESH", "EMPTY"},
                         use_mesh_modifiers=True, bake_anim=False, add_leaf_bones=False)
