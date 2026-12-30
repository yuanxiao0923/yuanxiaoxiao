using UnityEngine;
using MateEngine.Companion;

namespace MateEngine.Motion
{
    // Add a weighted pose after Animator and mouse tracking. No root or bone translations.
    [DefaultExecutionOrder(850)]
    public sealed class CompanionPerformance : MonoBehaviour
    {
        public static CompanionPerformance Instance { get; private set; }
        public static bool Active => Instance && Instance.interactive;
        public bool interactive { get; private set; }
        public string Current => pose.ToString();
        public float Weight => blend;
        public bool Acting => interactive && Now < until;
        enum Move { Rest, Type, Game, Music, Read, Chat, Stretch, Yawn, Hair, Glance, Wave,
                    Nod, Laugh, Shy, Think, Comfort, Disagree, Surprise, Pat, Tilt, Recoil,
                    Reach, Flinch, Land, Drag, Doze }
        struct Joint
        {
            public Transform bone;
            public Quaternion start, end;
        }
        readonly Joint[] joints = new Joint[34];
        Animator avatar;
        AvatarAnimatorController meter;
        AppMotionDirector director;
        MotionAccessories accessories;
        Transform spine, head, neck, hips;
        readonly Transform[] upper = new Transform[2], lower = new Transform[2], hands = new Transform[2];
        readonly Transform[] index = new Transform[2], middle = new Transform[2], little = new Transform[2];
        readonly Transform[,,] fingers = new Transform[2,4,3];
        Vector3 right, up, forward, origin;
        float length, blend, phase, until, nextIdle, wakeUntil, lastTap, proximity, pulse, volume, nextMeter;
        int priority, lastIdle = -1, side = 1, preview;
        bool previousDrag, saved;
        Move pose, action;
        static readonly Move[] IdleMoves = { Move.Stretch, Move.Hair, Move.Glance, Move.Yawn, Move.Wave };
        static readonly Move[] Demo = { Move.Wave, Move.Type, Move.Game, Move.Music, Move.Shy, Move.Stretch, Move.Think, Move.Laugh };
        static readonly string[] Labels = { "挥手", "打字", "游戏", "音乐", "害羞", "伸展", "思考", "开心" };
        float Now => Time.unscaledTime;

        void Awake()
        {
            Instance = this;
            director = GetComponent<AppMotionDirector>();
            interactive = PlayerPrefs.GetInt("companion.motion.interactive", 1) != 0;
            nextIdle = Now + Random.Range(12f, 18f);
            lastTap = -10;
            accessories = new MotionAccessories();
        }

        public void Toggle(bool value)
        {
            interactive = value;
            PlayerPrefs.SetInt("companion.motion.interactive", value ? 1 : 0);
            PlayerPrefs.Save();
            priority = 0; until = 0;
            nextIdle = Now + 12;
        }

        public string Preview()
        {
            if (!interactive) return "请先开启互动";
            if (!avatar || !avatar.isInitialized || avatar.GetCurrentAnimatorStateInfo(0).IsName("Intro"))
                return "请等角色登场";
            if (director.BlockedByNative()) return "当前动作尚未结束";
            int i = preview++ % Demo.Length;
            Play(Demo[i], 4.8f, 5, i == 4 ? "Fun" : "Joy");
            return Labels[i];
        }

        public void Bind(Animator a)
        {
            if (a == avatar && a) return;
            RestoreTail();
            tailReady = false;
            RestoreSkirt();
            skirtReady = false;
            Restore();
            accessories.Hide();
            avatar = a;
            pose = Move.Rest; blend = 0; until = 0; priority = 0; previousDrag = false;
            if (!a) return;
            meter = a.GetComponent<AvatarAnimatorController>();
            Transform Bone(HumanBodyBones b) => a.GetBoneTransform(b);
            spine = Bone(HumanBodyBones.Chest) ?? Bone(HumanBodyBones.Spine);
            neck = Bone(HumanBodyBones.Neck);
            head = Bone(HumanBodyBones.Head);
            hips = Bone(HumanBodyBones.Hips);
            BindTail();
            BindSkirt(a);
            upper[0] = Bone(HumanBodyBones.LeftUpperArm); upper[1] = Bone(HumanBodyBones.RightUpperArm);
            lower[0] = Bone(HumanBodyBones.LeftLowerArm); lower[1] = Bone(HumanBodyBones.RightLowerArm);
            hands[0] = Bone(HumanBodyBones.LeftHand); hands[1] = Bone(HumanBodyBones.RightHand);
            int k=0;
            foreach (var t in new[]{ spine, neck, head, upper[0], lower[0], hands[0], upper[1], lower[1], hands[1] })
                joints[k++].bone = t;
            for (int i=0;i<2;i++)
            {
                int first=(int)(i==0 ? HumanBodyBones.LeftIndexProximal : HumanBodyBones.RightIndexProximal);
                for(int f=0;f<4;f++) for(int j=0;j<3;j++)
                    joints[k++].bone=fingers[i,f,j]=Bone((HumanBodyBones)(first+3*f+j));
                index[i]=fingers[i,0,0]; middle[i]=fingers[i,1,0]; little[i]=fingers[i,3,0];
            }
            Debug.Log("[Performance] Humanoid ready. Arms: " + (hands[0] && hands[1]));
        }

        void Restore()
        {
            if (!saved) return;
            for (int i=0; i<joints.Length; i++)
            {
                var t = joints[i].bone;
                if (t && Quaternion.Angle(t.localRotation,joints[i].end) < .03f)
                    t.localRotation = joints[i].start;
            }
            saved = false;
        }
        // Lazuli's front and side panels each have three spring joints.
        // Adjust only the rendered pose. Restore the simulated rotations before the next step.
        readonly Joint[] skirt = new Joint[24];
        readonly Transform[] thighs = new Transform[2], knees = new Transform[2];
        bool skirtReady, skirtSaved;
        void BindSkirt(Animator a)
        {
            if (!hips) return;
            var root = hips.Find("Lazuli_Costume_Skirt_Root");
            if (!root) return;
            for (int s=0; s<2; s++)
            {
                thighs[s] = a.GetBoneTransform(s==0?HumanBodyBones.LeftUpperLeg:HumanBodyBones.RightUpperLeg);
                knees[s] = a.GetBoneTransform(s==0?HumanBodyBones.LeftLowerLeg:HumanBodyBones.RightLowerLeg);
                if (!thighs[s] || !knees[s]) return;
                for (int p=0; p<4; p++)
                {
                    string side = s==0?"L":"R";
                    string prefix = "Lazuli_Costume_Skirt_"+"ABCD"[p]+"_";
                    var t = root.Find(prefix+"Root_"+side);
                    for (int j=0; j<3; j++)
                    {
                        if (!t) return;
                        t=t.Find(prefix+side+".00"+(j+1));
                        if (!t) return;
                        skirt[s*12+p*3+j].bone=t;
                    }
                }
            }
            skirtReady=true;
        }
        void RestoreSkirt()
        {
            if (!skirtSaved) return;
            for(int i=0;i<skirt.Length;i++)
            {
                var t=skirt[i].bone;
                if(t && Quaternion.Angle(t.localRotation,skirt[i].end)<.1f)
                    t.localRotation=skirt[i].start;
            }
            skirtSaved=false;
        }
        float Lift(int s)
        {
            Vector3 d=Quaternion.Inverse(hips.rotation)*(knees[s].position-thighs[s].position);
            return Mathf.Clamp(Mathf.Atan2(d.z,-d.y)*Mathf.Rad2Deg,0,112);
        }
        void SeatSkirt()
        {
            if (!skirtReady || !avatar || !avatar.isActiveAndEnabled || !avatar.isInitialized || !hips) return;
            if (!avatar.GetBool("isWindowSit") && !avatar.GetBool("isSitting") &&
                !avatar.GetCurrentAnimatorStateInfo(0).IsName("WindowSit") &&
                !avatar.GetCurrentAnimatorStateInfo(0).IsName("Sitting")) return;
            float left=Lift(0),rightLift=Lift(1);
            float lift=Mathf.Max(left,rightLift);
            float weight=Mathf.SmoothStep(0,1,Mathf.InverseLerp(15,53,lift));
            if(weight<=0) return;
            skirtSaved=true;
            for(int i=0;i<skirt.Length;i++)
            {
                int panel=(i%12)/3, j=i%3;
                var t=skirt[i].bone;
                var before=t.localRotation;
                float pitch=panel==0?lift-21:panel==1?lift-12:panel==2?lift*.64f:lift*.29f;
                float angle=j==0?-Mathf.Max(0,pitch-4):j==1?6:15;
                skirt[i].start=before;
                t.localRotation=skirt[i].end=Quaternion.Slerp(before,Quaternion.AngleAxis(angle,Vector3.right),weight);
            }
        }
        // Individual spring joints can curl back into the shoes even when the
        // base is clear. Guide the whole chain while prone, including the bow.
        readonly Joint[] tail = new Joint[8];
        Transform tip;
        bool tailSaved, tailReady;
        void BindTail()
        {
            if (!hips) return;
            Transform t = hips.Find("Lazuli_Tail_Root");
            for (int i=0; i<tail.Length; ++i)
            {
                if (!t) return;
                tail[i].bone=t;
                t=t.Find(i==7 ? "Lazuli_Tail.007_end" : "Lazuli_Tail.00"+(i+1));
            }
            tip=t;
            tailReady=tip!=null;
        }
        void RestoreTail()
        {
            if (!tailSaved) return;
            for (int i=0; i<tail.Length; ++i)
            {
                var t=tail[i].bone;
                if (t && Quaternion.Angle(t.localRotation,tail[i].end)<.1f)
                    t.localRotation=tail[i].start;
            }
            tailSaved = false;
        }
        void PoseTail()
        {
            if (!tailReady || !tip || !hips || !avatar || !avatar.isActiveAndEnabled || !avatar.isInitialized) return;
            var state = avatar.GetCurrentAnimatorStateInfo(0);
            if (!avatar.GetBool("isWindowSit") && !avatar.GetBool("isSitting")
                && !state.IsName("WindowSit") && !state.IsName("Sitting")) return;
            var vertical = avatar.transform.up;
            float down = -Vector3.Dot(hips.forward, vertical);
            float blendTail = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(.30f, .80f, down));
            if (blendTail <= 0f) return;
            var sideAxis=avatar.transform.right;
            var back=-avatar.transform.forward;
            float time=Time.time;
            for (int i=0; i<tail.Length; ++i)
            {
                var t=tail[i].bone;
                var child=i==7 ? tip : tail[i+1].bone;
                float u=i/7f;
                float sway=Mathf.Sin(time*2.35f-u*2.5f);
                float arc=1.26f-.36f*u-1.55f*u*u*u*u+.20f*u*sway;
                float turn=1.22f-1.35f*u*u*u+.18f*u*Mathf.Sin(time*1.73f-2f*u);
                var horizontal=sideAxis*Mathf.Cos(turn)+back*Mathf.Sin(turn);
                var direction=horizontal*Mathf.Cos(arc)+vertical*Mathf.Sin(arc);
                var delta=Quaternion.FromToRotation(child.position-t.position,direction);
                tail[i].start=t.localRotation;
                t.rotation=Quaternion.Slerp(Quaternion.identity,delta,blendTail)*t.rotation;
                tail[i].end=t.localRotation;
            }
            tailSaved = true;
        }
        void Update() { RestoreTail(); RestoreSkirt(); Restore(); }
        void OnDisable() { RestoreTail(); RestoreSkirt(); Restore(); accessories?.Hide(); }
        void OnDestroy() { accessories?.Dispose(); if (Instance == this) Instance = null; }

        void Play(Move m, float seconds, int rank, string expression = "", int direction = 1)
        {
            if (!interactive || (Now < until && priority > rank)) return;
            action = m; priority = rank; until = Now + seconds; side = direction;
            if (pose == m && blend < .15f) phase = 0;
            wakeUntil = Now + seconds + 10;
            nextIdle = Now + seconds + Random.Range(19, 38);
            if (!string.IsNullOrEmpty(expression) && CompanionReaction.Instance)
                CompanionReaction.Instance.ReactExpression(expression);
        }

        public void AcknowledgeWake()
        {
            if (interactive && avatar && avatar.isInitialized && director && !director.BlockedByNative())
                Play(Move.Nod, 1.15f, 3, "Joy");
        }

        public void Tap(string part)
        {
            if (!interactive || Now - lastTap < .32f) return;
            lastTap = Now;
            int s = part.StartsWith("left") ? -1 : 1;
            switch (part)
            {
                case "head": Play(Move.Pat, 2.3f, 4, "Joy"); break;
                case "neck": Play(Move.Tilt, 1.7f, 4, "Fun"); break;
                case "leftHand": case "rightHand": Play(Move.Wave, 2.1f, 4, "Joy", s); break;
                case "leftArm": case "rightArm": Play(Move.Reach, 1.6f, 4, "Fun", s); break;
                case "feet": case "leftLeg": case "rightLeg": Play(Move.Flinch, 1.3f, 4, "Fun", s); break;
                case "chest": case "hip": Play(Move.Recoil, 1.6f, 4, "", -1); break;
                case "belly": Play(Move.Laugh, 1.8f, 4, "Joy"); break;
                default: Play(Move.Tilt, 1.6f, 4, "Fun"); break;
            }
        }

        static bool Has(string s, params string[] words)
        {
            foreach (var w in words) if (s.Contains(w)) return true;
            return false;
        }

        public void Reply(string text, string userText = "")
        {
            if (!interactive || string.IsNullOrWhiteSpace(text)) return;
            float d = Mathf.Clamp(1.8f + text.Length * .065f, 2.3f, 5.2f);
            if (!string.IsNullOrEmpty(userText) && Has(userText,"我很难过","好累","不开心","心情不好","我好紧张")) Play(Move.Comfort,d,3,"Sorrow");
            else if (!string.IsNullOrEmpty(userText) && Has(userText,"你好可爱","你真可爱","你真棒","你好漂亮","你真漂亮","喜欢你")) Play(Move.Shy,d,3,"Fun");
            else if (Has(text,"难过","别怕","抱抱","辛苦","没关系","陪着","伤心","对不起","不开心","担心","抱歉")) Play(Move.Comfort,d,3,"Sorrow");
            else if (Has(text,"生气","不可以","不行","讨厌","不要这样","哼！","哼，")) Play(Move.Disagree,d,3,"Angry");
            else if (Has(text,"害羞","脸红","夸我","不好意思","喜欢你","谢谢夸奖","心动")) Play(Move.Shy,d,3,"Fun");
            else if (Has(text,"哈哈","开心","好棒","太好了","太厉害","嘿嘿","真棒","恭喜","耶！")) Play(Move.Laugh,d,3,"Joy");
            else if (Has(text,"你好","再见","早安","嗨，","回来了","拜拜","欢迎")) Play(Move.Wave,2.8f,3,"Joy");
            else if (Has(text,"困了","晚安","睡觉","打哈欠")) Play(Move.Yawn,d,3);
            else if (Has(text,"居然","竟然","哇","天哪","真的吗")) Play(Move.Surprise,2.1f,3,"Fun");
            else if (Has(text,"想想","也许","可能","思考","建议","？","?")) Play(Move.Think,d,3);
            else Play(Move.Nod,d,3);
        }

        Move Choose()
        {
            string cat = director.enabled ? director.currentCategory : "";
            bool busy = cat=="office" || cat=="devtool" || cat=="game" || cat=="media";
            if (Now < until && interactive && (priority>1 || !busy)) return action;
            if (busy)
            {
                until=0;
                nextIdle=Now+12f;
                if (cat=="game") return Move.Game;
                if (cat=="media") return Move.Music;
                return Move.Type;
            }
            priority = 0;
            if (CompanionVoiceSink.Instance && CompanionVoiceSink.Instance.IsSpeaking)
                return interactive ? Move.Chat : Move.Rest;
            float idle = director.enabled ? director.IdleSeconds : -1;
            if (interactive && idle > 210 && Now > wakeUntil && cat != "media") return Move.Doze;
            if (interactive && Now > nextIdle)
            {
                int h = System.DateTime.Now.Hour;
                int i = (h >= 23 || h < 6) && lastIdle != 3 ? 3 : Random.Range(0,IdleMoves.Length);
                if (i == lastIdle) i = (i+1) % IdleMoves.Length;
                lastIdle = i;
                Play(IdleMoves[i], i == 0 || i == 3 ? 3.6f : 2.5f, 1);
                nextIdle = Now + Random.Range(.78f,1.24f) * Mathf.Max(15f,director.idleGestureSeconds);
                return action;
            }
            switch (cat)
            {
                case "browser": return Move.Read;
                case "chat": return Move.Chat;
                default: return Move.Rest;
            }
        }

        void LateUpdate()
        {
            SeatSkirt();
            PoseTail();
            if (!avatar || !avatar.isActiveAndEnabled || !avatar.isInitialized || !head || !hips ||
                !upper[0] || !upper[1] || !lower[0] || !lower[1] || !hands[0] || !hands[1] || !spine || !director)
            { accessories.Hide(); return; }
            bool dragging = avatar.GetBool("isDragging");
            if (previousDrag && !dragging) Play(Move.Land, .86f, 4);
            previousDrag = dragging;
            var st = avatar.GetCurrentAnimatorStateInfo(0);
            bool blocked = director.BlockedByNative() || (!dragging && !st.IsName("Idle") &&
                !st.IsName("Sitting") && !st.IsName("WindowSit") && !st.IsName("Talk") && !st.IsName("Drag"));
            if (blocked || (!interactive && !director.enabled))
            {
                accessories.Hide(); blend = 0; pose = Move.Rest; proximity = 0;
                return;
            }
            Move desired = dragging ? (interactive ? Move.Drag : Move.Rest) : Choose();
            float dt = Mathf.Min(Time.unscaledDeltaTime, .08f);
            if (desired != pose)
            {
                blend = Mathf.MoveTowards(blend, 0, dt * 4);
                if (blend <= 0) { pose = desired; phase = 0; }
            }
            else blend = Mathf.MoveTowards(blend,1,dt * (pose == Move.Land ? 10 : 2.8f));
            phase += dt;
            float w = Mathf.SmoothStep(0,1,blend);
            right = (upper[1].position - upper[0].position).normalized;
            up = Vector3.ProjectOnPlane(avatar.transform.up,right).normalized;
            forward = Vector3.Cross(right,up).normalized;
            origin = (upper[0].position + upper[1].position)*.5f;
            length = Vector3.Distance(upper[1].position,lower[1].position) + Vector3.Distance(lower[1].position,hands[1].position);
            if (length < .0001f || forward.sqrMagnitude < .9f) { accessories.Hide(); return; }
            for (int i=0;i<joints.Length;i++) if (joints[i].bone) joints[i].start=joints[i].bone.localRotation;
            saved = true;
            Animate(w,dt);
            for (int i=0;i<joints.Length;i++) if (joints[i].bone) joints[i].end=joints[i].bone.localRotation;
        }

        Vector3 Point(float x,float y,float z) => origin + length * (right*x + up*y + forward*z);
        void Lean(Transform t,float pitch,float yaw,float roll,float w)
        {
            if (!t) return;
            t.rotation = Quaternion.AngleAxis(w*roll,forward) * Quaternion.AngleAxis(w*yaw,up) *
                         Quaternion.AngleAxis(w*pitch,right) * t.rotation;
        }

        // Analytic elbow with a downward/outward pole. Clamp the reach to prevent an elbow flip.
        void Arm(int sign, Vector3 target, float w, float wrist = 0, bool grip = false)
        {
            int i = sign < 0 ? 0 : 1;
            Transform a=upper[i], b=lower[i], c=hands[i];
            if (!a || !b || !c || w <= 0) return;
            Vector3 p=a.position, delta=target-p;
            float l1=Vector3.Distance(p,b.position), l2=Vector3.Distance(b.position,c.position);
            if (Mathf.Min(l1,l2,delta.magnitude)<.00001f) return;
            Vector3 dir=delta.normalized;
            float d=Mathf.Clamp(delta.magnitude, Mathf.Abs(l1-l2)+.002f*length, (l1+l2)*.986f);
            float x=(d*d+l1*l1-l2*l2)/(2*d);
            Vector3 outward = right*sign;
            Vector3 pole=Vector3.ProjectOnPlane(outward*.72f-up-forward*.38f,dir).normalized;
            Vector3 elbow=p+dir*x+pole*Mathf.Sqrt(Mathf.Max(0,l1*l1-x*x));
            Quaternion original=a.localRotation, fore=b.localRotation;
            a.rotation=Quaternion.FromToRotation(b.position-p,elbow-p)*a.rotation;
            b.rotation=Quaternion.FromToRotation(c.position-b.position,p+dir*d-b.position)*b.rotation;
            Quaternion solved=b.localRotation;
            a.localRotation=Quaternion.Slerp(original,a.localRotation,w);
            b.localRotation=Quaternion.Slerp(fore,solved,w);
            Lean(c,wrist,0,0,w);
            if (grip) Lean(c,0,0,-sign*12,w);
        }

        // Orient the hand from measured knuckles. Humanoid rigs do not share local bone axes.
        void Palm(int sign,Vector3 pointing,Vector3 thumb,float weight,float curl=0)
        {
            int i=sign<0?0:1;
            var hand=hands[i];
            if (!index[i] || !middle[i] || !little[i]) return;
            Vector3 along=(middle[i].position-hand.position).normalized;
            Vector3 across=(index[i].position-little[i].position).normalized;
            if (Vector3.Cross(along,across).sqrMagnitude<.01f) return;
            // Transport the knuckle frame onto the forearm before measuring pronation.
            Vector3 arm=(hand.position-lower[i].position).normalized;
            if (arm.sqrMagnitude<.9f) return;
            Quaternion swing=Quaternion.FromToRotation(arm,pointing.normalized);
            pointing=Quaternion.Slerp(Quaternion.identity,swing,55f/Mathf.Max(55f,Quaternion.Angle(Quaternion.identity,swing)))*arm;
            if (Vector3.Cross(pointing,thumb).sqrMagnitude<.005f) return;
            Quaternion from=Quaternion.LookRotation(along,across);
            Quaternion to=Quaternion.LookRotation(pointing,thumb);
            Vector3 startSide=Quaternion.FromToRotation(along,arm)*(from*Vector3.up);
            Vector3 endSide=Quaternion.FromToRotation(pointing,arm)*(to*Vector3.up);
            float angle=Mathf.Atan2(Vector3.Dot(arm,Vector3.Cross(startSide,endSide)),Vector3.Dot(startSide,endSide))*Mathf.Rad2Deg;
            float roll=Mathf.Clamp(angle,-115,115)*weight;
            Quaternion turn=Quaternion.AngleAxis(roll,arm);
            lower[i].rotation=turn*lower[i].rotation;
            from=turn*from;
            hand.rotation=Quaternion.Slerp(hand.rotation,to*Quaternion.Inverse(from)*hand.rotation,weight);
            Vector3 aim=(middle[i].position-hand.position).normalized;
            Vector3 axis=-sign*Vector3.ProjectOnPlane(index[i].position-little[i].position,aim).normalized;
            for (int f=0;f<4;f++)
            {
                float bend=curl;
                if (pose==Move.Type) bend+=8*Mathf.Sin(phase*16+f*2.1f+i);
                for (int j=0;j<2;j++)
                {
                    Transform joint=fingers[i,f,j], tip=fingers[i,f,j+1];
                    if (!joint || !tip) continue;
                    Vector3 dest=Quaternion.AngleAxis(bend*(j==0?.6f:1.5f),axis)*aim;
                    var delta=Quaternion.FromToRotation((tip.position-joint.position).normalized,dest);
                    joint.rotation=Quaternion.Slerp(Quaternion.identity,delta,weight*.91f)*joint.rotation;
                }
            }
        }

        void Animate(float w,float dt)
        {
            float t=phase, s=Mathf.Sin(t*3.3f), bob=Mathf.Sin(t*6.5f);
            int dir=side;
            float pitch=0,yaw=0,roll=0,bend=0,twist=0,sway=0;
            string prop=null;
            Vector3 center=origin;
            Quaternion rot=Quaternion.LookRotation(forward,up);
            float scale=length;
            switch(pose)
            {
                case Move.Type:
                    bend=5; pitch=12+2*s; yaw=4*Mathf.Sin(t*1.6f);
                    center=Point(0,-.51f,.63f); rot*=Quaternion.Euler(12,0,0); prop="keyboard";
                    break;
                case Move.Game:
                    bend=4; pitch=6; sway=3*s; yaw=6*Mathf.Sin(t*2);
                    center=Point(.04f*s,-.31f+.02f*bob,.61f);
                    rot*=Quaternion.Euler(-15,5*s,9*s); prop="controller";
                    break;
                case Move.Music:
                    if (Now >= nextMeter)
                    {
                        nextMeter=Now+.05f;
                        volume=meter ? meter.PlaybackPeak() : 0;
                    }
                    pulse=Mathf.Lerp(pulse,Mathf.Clamp01(volume*4),dt*(volume*4>pulse?16:6));
                    float beat=Mathf.Sin(t*4.6f);
                    sway=beat*(3+5*pulse); yaw=beat*6; pitch=-3+7*pulse; roll=4*beat;
                    break;
                case Move.Chat: pitch=2*bob; yaw=5*Mathf.Sin(t*1.9f); sway=2*s; break;
                case Move.Read: pitch=6+2*Mathf.Cos(t*1.2f); yaw=8*Mathf.Sin(t*.92f); roll=3; break;
                case Move.Stretch: bend=-8; pitch=-12; sway=5*Mathf.Sin(t*2); break;
                case Move.Yawn: pitch=-10+5*s; bend=5; roll=-5; break;
                case Move.Hair: roll=-12; yaw=12; break;
                case Move.Glance: yaw=22*Mathf.Sin(t*2.7f); twist=yaw*.4f; roll=-4; break;
                case Move.Nod: pitch=5+6*bob; twist=4*s; break;
                case Move.Laugh: pitch=-5+4*bob; bend=5+4*Mathf.Sin(t*13); roll=5*s; break;
                case Move.Shy: pitch=14+3*s; yaw=-19; roll=10; twist=9; bend=6; break;
                case Move.Think: pitch=7; yaw=12+3*s; roll=-9; break;
                case Move.Comfort: pitch=7+3*s; bend=7; roll=7; break;
                case Move.Disagree: yaw=16*bob; pitch=-5; twist=7; break;
                case Move.Surprise: pitch=-15; bend=-8; break;
                case Move.Wave: roll=-dir*9; sway=dir*4; break;
                case Move.Pat: pitch=12+4*s; roll=11*Mathf.Sin(t*4); bend=5; break;
                case Move.Tilt: roll=14; yaw=-7; break;
                case Move.Reach: yaw=dir*11; sway=-dir*6; break;
                case Move.Flinch: pitch=15; sway=dir*8; twist=-dir*9; break;
                case Move.Recoil: bend=-10; yaw=16; roll=-9; break;
                case Move.Land: bend=15*Mathf.Exp(-4*t)*Mathf.Sin(t*11);pitch=bend*.8f;break;
                case Move.Drag: roll=6*s; sway=4*bob;break;
                case Move.Doze: pitch=22+4*Mathf.Sin(t*2); bend=10; roll=9; break;
            }
            if (interactive && !Application.isBatchMode && pose!=Move.Drag && pose!=Move.Doze && pose!=Move.Type && pose!=Move.Game)
            {
                var cam=Camera.main;
                if (cam && !CompanionPanel.IsPointerOverCard(Input.mousePosition))
                {
                    Vector3 hp=cam.WorldToScreenPoint(head.position);
                    float radius=Mathf.Max(42,Vector3.Distance(hp,cam.WorldToScreenPoint(hips.position))*.84f);
                    Vector2 delta=(Vector2)(Input.mousePosition-hp)/radius;
                    proximity=Mathf.MoveTowards(proximity,Mathf.Clamp01(1-delta.magnitude),dt*4);
                    roll+=delta.x*13*proximity; bend+=4*proximity;
                }
            }
            Lean(spine,bend+Mathf.Sin(Now*2.1f)*.8f,twist,sway,w);
            Lean(neck,pitch*.3f,yaw*.3f,roll*.3f,w);
            Lean(head,pitch*.7f,yaw*.7f,roll*.7f,w);
            switch(pose)
            {
                case Move.Type:
                    for (int i=-1;i<=1;i+=2)
                    {
                        float key=Mathf.Sin(t*15+i*1.5f);
                        Arm(i,center+length*(right*(i*.2f+.035f*Mathf.Sin(5*t+i))+up*(.145f+.018f*key)-forward*.175f),w,5*key);
                        Palm(i,forward-.29f*up-.2f*i*right,-i*right,w,18);
                    }
                    break;
                case Move.Game:
                    for(int i=-1;i<=1;i+=2)
                    {
                        Arm(i,center+rot*new Vector3(i*.288f,-.048f,-.079f)*length,w,bob*4,true);
                        Palm(i,rot*new Vector3(-i*.64f,.12f,1),up,w,41+3*bob);
                    }
                    break;
                case Move.Music:
                    Vector3 tip=head.position+length*(forward*.39f-up*.135f+right*.06f);
                    Vector3 axis=(up*.85f-right*.32f-forward*.35f).normalized;
                    Arm(1,tip-axis*length*.31f+right*.105f*length-forward*.05f*length,w,-8,true);
                    Palm(1,forward-.55f*right,axis,w,55);
                    center=hands[1].position+length*(axis*.092f-right*.105f+forward*.05f);
                    rot=Quaternion.FromToRotation(Vector3.up,axis);prop="microphone";
                    Arm(-1,Point(-.55f,-.34f+.18f*s,.4f),w*.7f);
                    Palm(-1,forward-right*.3f,up,w*.7f,18);break;
                case Move.Chat: case Move.Nod:
                    float talk=w*(.5f+.38f*Mathf.Sin(t*2));
                    Arm(1,Point(.42f,-.24f+.13f*s,.53f),talk,8*s);
                    Palm(1,forward+up*.35f,up+right*.45f,talk,15); break;
                case Move.Wave:
                    Arm(dir,Point(dir*(.69f+.15f*Mathf.Sin(10*t)),.22f+.04f*s,.38f),w,7*bob);
                    Palm(dir,up+right*dir*.45f*Mathf.Sin(10*t),-dir*right,w);break;
                case Move.Stretch: case Move.Surprise:
                    for(int i=-1;i<=1;i+=2)
                    {
                        Arm(i,Point(i*(.65f+.08f*s),pose==Move.Stretch?.79f:.14f,.32f),w);
                        Palm(i,up+right*i*.3f,-right*i,w);
                    }
                    break;
                case Move.Think: case Move.Yawn: case Move.Hair:
                    Vector3 handTarget = pose==Move.Hair ? new Vector3(.27f,.18f+.1f*s,.07f) :
                        pose==Move.Yawn ? new Vector3(.09f,-.105f,.25f) : new Vector3(.15f,-.275f,.25f);
                    Arm(1,head.position+rot*handTarget*length,w,4*s);
                    Palm(1,pose==Move.Think ? up*.65f-right*.55f : up*.9f-right*.32f,
                         -forward+right*(pose==Move.Hair?.12f:.8f),w,pose==Move.Think ? 42 : 10);
                    break;
                case Move.Laugh: case Move.Shy: case Move.Disagree: case Move.Recoil:
                    for(int i=-1;i<=1;i+=2)
                    {
                        Arm(i,Point(i*(pose==Move.Disagree?.048f:.19f),-.21f+.025f*i*s,.45f+i*.037f),w);
                        bool push=pose==Move.Recoil || pose==Move.Disagree;
                        Palm(i,up-i*right*(push?.22f:.38f),push ? -i*right : -forward+i*right*.85f,w,push?4:16);
                    }
                    break;
                case Move.Reach: case Move.Comfort:
                    int sideSign=pose==Move.Comfort?1:dir;
                    Arm(sideSign,Point(sideSign*.3f,-.11f+.05f*s,.78f),w);
                    Palm(sideSign,forward,up-sideSign*right*.45f,w,12);break;
            }
            if (!(priority == 5 && Now < until) && string.IsNullOrEmpty(director.Prop)) prop=null;
            accessories.Show(prop,center,rot,scale*Mathf.SmoothStep(0,1,Mathf.InverseLerp(.55f,.96f,w)),avatar.gameObject.layer);
        }
    }
}


