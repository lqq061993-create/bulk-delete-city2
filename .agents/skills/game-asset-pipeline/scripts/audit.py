"""Read-only Blender scene audit. Counts evaluated mesh objects, excluding instances."""
import bpy
import json
import os

scene = bpy.context.scene
deps = bpy.context.evaluated_depsgraph_get()
rows = []
for source in bpy.context.view_layer.objects:
    if source.type != "MESH":
        continue
    obj = source.evaluated_get(deps)
    mesh = obj.to_mesh()
    try:
        mesh.calc_loop_triangles()
        rows.append({
            "object": source.name,
            "triangles": len(mesh.loop_triangles),
            "uv_layers": len(mesh.uv_layers),
            "materials": sum(m is not None for m in mesh.materials),
            "dimensions_bu": [round(x, 5) for x in obj.dimensions],
            "scale": [round(x, 5) for x in obj.scale],
            "mirrored": obj.matrix_world.to_3x3().determinant() < 0,
            "degenerate_local": sum(t.area <= 1e-12 for t in mesh.loop_triangles),
        })
    finally:
        obj.to_mesh_clear()

missing = []
for image in bpy.data.images:
    if image.source == "FILE" and not image.packed_file:
        path = bpy.path.abspath(image.filepath, library=image.library)
        if not os.path.isfile(path):
            missing.append(image.name)
print("ASSET_AUDIT " + json.dumps({
    "unit_system": scene.unit_settings.system,
    "unit_scale": scene.unit_settings.scale_length,
    "objects": rows, "total_triangles": sum(r["triangles"] for r in rows),
    "missing_file_images": missing}, ensure_ascii=False))
