// Onion-skin drawing: a cel's premultiplied tile, tinted toward `tint` and faded by `opacity`.
// Keeps the drawing's alpha (line shapes, soft edges) and most of its darkness.
shader_type canvas_item;
render_mode blend_premul_alpha;

uniform vec3 tint = vec3(1.0, 0.2, 0.2);
uniform float tint_amount = 0.75;
uniform float opacity = 0.5;

void fragment() {
	vec4 c = texture(TEXTURE, UV);
	vec3 straight = c.a > 0.0 ? c.rgb / c.a : vec3(0.0);
	float a = c.a * opacity;
	COLOR = vec4(mix(straight, tint, tint_amount) * a, a);
}
