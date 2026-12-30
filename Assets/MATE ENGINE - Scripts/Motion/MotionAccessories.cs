using UnityEngine;
using System.Collections.Generic;

namespace MateEngine.Motion
{
    // Small rigid props in units of arm length. Bake each color group once, no physics.
    internal sealed class MotionAccessories
    {
        readonly Dictionary<string,GameObject> cache=new Dictionary<string,GameObject>();
        readonly List<Object> owned=new List<Object>();
        readonly Dictionary<int,Material> palette=new Dictionary<int,Material>();
        readonly Dictionary<int,List<CombineInstance>> parts=new Dictionary<int,List<CombineInstance>>();
        GameObject current;
        const int Ink=0x25263F, Shell=0xE6E4FE, Blue=0x69E0ED, Rose=0xFF769B, Lilac=0x9C90FE;
        static Mesh cube, ball, cylinder;
        static Mesh Template(PrimitiveType p)
        {
            var temp=GameObject.CreatePrimitive(p);
            temp.SetActive(false);
            var mesh=temp.GetComponent<MeshFilter>().sharedMesh;
            Object.Destroy(temp);
            return mesh;
        }
        void Part(Mesh mesh,int color,Vector3 pos,Vector3 size,float angle=0)
        {
            if (!parts.TryGetValue(color,out var list)) parts[color]=list=new List<CombineInstance>();
            list.Add(new CombineInstance {mesh=mesh,transform=Matrix4x4.TRS(pos,Quaternion.Euler(0,0,angle),size)});
        }
        Material Paint(int rgb)
        {
            if (palette.TryGetValue(rgb,out var m)) return m;
            var shader=Shader.Find("Standard") ?? Shader.Find("Sprites/Default") ?? Shader.Find("UI/Default");
            m=new Material(shader);
            Color c=new Color32((byte)(rgb>>16),(byte)(rgb>>8),(byte)rgb,255);
            m.color=c;
            if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness",.31f);
            if (m.HasProperty("_EmissionColor"))
            {
                m.EnableKeyword("_EMISSION");
                m.SetColor("_EmissionColor",c*(rgb==Blue?.62f:.23f));
            }
            owned.Add(m); palette[rgb]=m; return m;
        }
        GameObject Build(string id,int layer)
        {
            if (!cube) cube=Template(PrimitiveType.Cube);
            if (!ball) ball=Template(PrimitiveType.Sphere);
            if (!cylinder) cylinder=Template(PrimitiveType.Cylinder);
            var root=new GameObject("Gesture_"+id);
            root.layer=layer;
            parts.Clear();
            if (id=="keyboard")
            {
                Part(cube,Ink,Vector3.zero,new Vector3(.85f,.038f,.304f));
                Part(cube,Blue,new Vector3(0,0,.153f),new Vector3(.79f,.01f,.006f));
                for(int j=0;j<4;j++)
                for(int i=0;i<12;i++)
                {
                    if(j==0 && i>=4 && i<=7) continue;
                    bool space=j==0 && i==3;
                    int c=space?Blue:(i==0&&j==3?Rose:(i==11||i==0||j==0?Lilac:Shell));
                    Part(cube,c,new Vector3(space?0:(i-5.5f)*.068f,.029f,(j-1.5f)*.069f),
                         new Vector3(space?.33f:.06f,.028f,.059f));
                }
            }
            else if(id=="controller")
            {
                Part(ball,Ink,Vector3.zero,new Vector3(.43f,.16f,.14f));
                foreach(int i in new[]{-1,1})
                {
                    Part(ball,Shell,new Vector3(i*.154f,-.032f,0),new Vector3(.15f,.27f,.15f),i*24);
                    Part(ball,Ink,new Vector3(i*.084f,.045f,-.048f),Vector3.one*.075f);
                    Part(ball,Lilac,new Vector3(i*.084f,.07f,-.062f),Vector3.one*.048f);
                }
                Part(cube,Blue,new Vector3(0,.012f,.069f),new Vector3(.095f,.019f,.01f));
                Part(cube,Ink,new Vector3(-.14f,.013f,.072f),new Vector3(.068f,.02f,.015f));
                Part(cube,Ink,new Vector3(-.14f,.013f,.072f),new Vector3(.02f,.068f,.015f));
                for(int i=0;i<4;i++)
                    Part(ball,new[]{Rose,Blue,Ink,Lilac}[i],new Vector3(.14f+.032f*Mathf.Sin(i*1.5708f),.014f+.032f*Mathf.Cos(i*1.5708f),.073f),Vector3.one*.026f);
            }
            else
            {
                Part(cylinder,Ink,Vector3.zero,new Vector3(.073f,.16f,.073f));
                Part(cylinder,Lilac,Vector3.up*.115f,new Vector3(.085f,.025f,.085f));
                Part(ball,0x626482,Vector3.up*.212f,new Vector3(.143f,.17f,.143f));
                Part(cylinder,Ink,Vector3.up*.21f,new Vector3(.15f,.008f,.15f));
                Part(cylinder,Blue,Vector3.up*.14f,new Vector3(.091f,.011f,.091f));
                Part(cylinder,Rose,Vector3.down*.143f,new Vector3(.076f,.008f,.076f));
            }
            foreach(var group in parts)
            {
                var go=new GameObject("Detail");go.layer=layer;
                go.transform.SetParent(root.transform,false);
                var mesh=new Mesh();
                mesh.CombineMeshes(group.Value.ToArray(),true,true);
                owned.Add(mesh);
                go.AddComponent<MeshFilter>().sharedMesh=mesh;
                var renderer=go.AddComponent<MeshRenderer>();
                renderer.sharedMaterial=Paint(group.Key);
                renderer.shadowCastingMode=UnityEngine.Rendering.ShadowCastingMode.Off;
            }
            parts.Clear();
            return root;
        }
        public void Show(string id,Vector3 pos,Quaternion rot,float size,int layer)
        {
            if (id==null || size<.0001f) { Hide(); return; }
            if (!cache.TryGetValue(id,out var root) || !root) cache[id]=root=Build(id,layer);
            if(current!=root)
            {
                Hide(); current=root; current.SetActive(true);
                foreach(Transform child in root.transform) child.gameObject.layer=layer;
            }
            root.transform.SetPositionAndRotation(pos,rot);
            root.transform.localScale=Vector3.one*size;
        }
        public void Hide(){ if(current) current.SetActive(false);current=null; }
        public void Dispose()
        {
            foreach(var go in cache.Values) if(go) Object.Destroy(go);
            foreach(var obj in owned) if(obj) Object.Destroy(obj);
        }
    }
}
