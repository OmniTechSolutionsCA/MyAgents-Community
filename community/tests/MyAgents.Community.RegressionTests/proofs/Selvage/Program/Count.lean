import Selvage.Program.Loop

/-!
# Methods that count (ADR-14)

A rule about the same entries in any order needs to know how often an entry occurs. `countEnter` and `countAround` yield what is
left to show for a method that takes an array or a list and a value and counts in one loop: before position `i` it has counted the
entries that are the same as the value. `count_sound` proves that it then counts all of them, for every length. `anyOrder_iff` says
what comparing the numbers means. Nothing here is trusted.
-/

namespace Selvage.Program
open Selvage

/-- From the start to the first arrival. The list exists. -/
def countEnter (p : Program) (fuel t : Nat) (L : Loop) : VC :=
  match p.image.method t with
  | some m => match m.params, start m.params 0 with
    | [.items _ _, _], some (args, known) => .assume known (.assume (.not (isNull (.arg 0))) (enterVC p t args fun f =>
        runToVC m.params p L.head fuel f ⟨[], [], [], [(isNull (.arg 0), false)], [], none⟩
          (arriveVC L f.method f.code (.lit 0) (some (.lit 0)) .tt) fun _ _ => .fail))
    | _, _ => .fail
  | none => .fail

/-- One pass: the entry is counted if it is the same as the value, and after the last one the method returns the number. -/
def countAround (it : Items) (p : Program) (fuel t : Nat) (L : Loop) : VC :=
  match p.image.method t, assoc p.codes t with
  | some m, some code => match m.params, start m.params 0 with
    | [.items _ k, _], some ([_, y], known) => match itemValue (.arg 0) k with
      | some (x, hx) =>
        .assume known (assumeAll L.facts (.assume (.and (.le (.lit 0) .index) (.and (.lt .index (.lit 2147483648)) (.le .index (.len (.arg 0)))))
          (.assume (lengthTerm (.arg 0)) (.assume (.and (.le (.lit 0) .tally) (.le .tally .index)) (
            branch (.lt .index (.len (.arg 0))) ⟨[], [], [], learnAll [] L.facts, [], none⟩ fun inside w =>
              if inside then .assume hx (sameVC m.params p it x y w fun t w => branch t w fun hit w =>
                runToVC m.params p L.head fuel ⟨m, code, L.args, L.locals, [], L.head⟩ w
                  (arriveVC L m code (.add .index (.lit 1)) (some (if hit then .add .tally (.lit 1) else .tally)) .tt) fun _ _ => .fail)
              else runToVC m.params p L.head fuel ⟨m, code, L.args, L.locals, [], L.head⟩ w (fun _ _ => .fail) fun r w => match r with
                | some (.i32 u) => if w.pure = true then .done (.eq u .tally) else .fail
                | _ => .fail)))))
      | none => .fail
    | _, _ => .fail
  | _, _ => .fail

theorem count_sound {it : Items} {p : Program} {t : Nat} (fuel : Nat) (L : Loop) (enter : ∀ E, (countEnter p fuel t L).holds E)
    (around : ∀ E, (countAround it p fuel t L).holds E) : it.Counted p t := by
  intro W hW m b k kx hm hparams r ys x hget hkx
  let args : List Value := [.ref (some r), x]
  let E0 : Env := { image := p.image, params := m.params, args := args, world := W }
  let E : Nat → (Nat → Value) → Env := fun i J => { image := p.image, params := m.params, args := args, world := W, index := i, junk := J, equal := E0.entries it }
  have hA : ArgsOk p.image W.heap m.params args := by
    rw [hparams]; exact .cons ⟨_, rfl, fun a ha => by cases ha; exact ⟨ys, hget⟩⟩ (.cons hkx .nil)
  have hR (i J) : (E i J).RuleOk p := fun r h => by cases h
  have hloc (i J) : (E i J).loc (.arg 0) = some r := rfl
  have hitems (i J) : (E i J).items ((E i J).loc (.arg 0)) = ys := items_eq (hloc i J) hget
  have hmax := (hW.arrays r b k ys hget).1
  have htally (i J) : (E i J).int .tally = ((ys.take i).countP (E0.entries it · x) : Nat) := by
    simp only [Env.int, hitems]; rfl
  let Q : Option Value → World → Prop := fun v W' => v = some (.num (.i32 (.ofNat 32 (ys.countP (E0.entries it · x))))) ∧ W' = W
  let F := E 0 fun _ => .code 0
  -- The way to the loop.
  have h := enter F
  unfold countEnter at h
  simp only [hm, hparams] at h
  split at h
  case h_2 => exact h.elim
  rename_i vs known _ hstart
  rw [← hparams] at hstart
  have facts0 (i J) := start_sound (E := E i J) hA hstart
  have hknown : ¬ F.prop (isNull (.arg 0)) := by rw [isNull_iff]; intro h; cases h
  replace h := h (facts0 0 _).1 hknown
  obtain ⟨f, hf, hfok, h⟩ := enterVC_sound ((facts0 0 _).2.2 0) h
  rw [(facts0 0 _).2.1] at hf
  have hfm : f.method = m ∧ assoc p.codes t = some f.code := by
    simp only [Selvage.Program.enter] at hf
    split at hf
    · rename_i m' code h1 h2
      split at hf
      · simp only [Option.some.injEq, SFrame.den, Frame.mk.injEq] at hf
        rw [hm] at h1; cases h1
        exact ⟨hf.1.symm, by rw [h2, hf.2.1]⟩
      · cases hf
    · cases hf
  suffices hret : Returns p Q (f.den F) W by
    obtain ⟨n, v, W', hrun, rfl, rfl⟩ := hret
    exact ⟨f.den F, n, hf, hrun⟩
  rw [← hparams] at h
  -- The loop.
  have hloop : ∀ code, assoc p.codes t = some code → ∀ n (g : Frame) (u : World),
      (∃ i J, u = W ∧ g = (SFrame.mk m code L.args L.locals [] L.head).den (E i J) ∧ (SFrame.mk m code L.args L.locals [] L.head).Ok (E i J) 0 ∧
        i ≤ ys.length ∧ (∀ t ∈ L.facts, (E i J).prop t) ∧ n = ys.length - i) → Returns p Q g u := by
    intro code hcode
    refine loop_rule _ ?_
    rintro n g u ⟨i, J, rfl, rfl, hfr, hle, hfacts, rfl⟩
    have h := around (E i J)
    unfold countAround at h
    simp only [hm, hcode] at h
    split at h
    case h_2 => exact h.elim
    rename_i b' k' kx' l y known' hparams' hstart'
    rw [hparams] at hparams'
    simp only [List.cons.injEq, Kind.items.injEq, and_true] at hparams'
    obtain ⟨⟨rfl, rfl⟩, rfl⟩ := hparams'
    rw [hstart] at hstart'
    cases hstart'
    split at h
    case h_2 => exact h.elim
    rename_i sx hx hitem
    have hlen : (E i J).int (.len (.arg 0)) = ys.length := by simp only [Env.int, hitems]
    have hidx : (E i J).int .index = i := by simp only [Env.int]; rfl
    have hcle : (ys.take i).countP (E0.entries it · x) ≤ i := Nat.le_trans List.countP_le_length (by rw [List.length_take]; omega)
    have e0 : (E i J).int (.lit 0) = 0 := by simp only [Env.int]
    replace h := assumeAll_sound (h (facts0 i J).1) hfacts
    replace h := h (by simp only [Env.prop, hlen, hidx, e0]; simp only [Env.int]; omega)
      (by simp only [lengthTerm, Env.prop, hlen, e0]; simp only [Env.int]; omega)
      (by simp only [Env.prop, htally, hidx, e0]; omega)
    have hp1 : PathOk (E i J) (learnAll [] L.facts) := learnAll_sound (by intro e he; cases he) hfacts
    obtain ⟨inside, w2, hsame, hpath, hb, h⟩ := branch_sound hp1 h
    have hr2 : Rep (E i J) w2 u := (initial_rep hp1 (by intro r h; cases h)).same hsame hpath
    simp only [Env.prop, hlen, hidx] at hb
    have hy : AllOk (E i J) 0 [l, y] := (facts0 i J).2.2 0
    cases inside
    · have hi : i = ys.length := by
        have : ¬ ((i : Int) < ys.length) := fun h => by have := hb.mpr h; cases this
        omega
      rcases runTo_sound (E := E i J) rfl hW (hR i J) L.head fuel hr2 (by rw [hsame.news]; exact hfr) h with ⟨n, v, W', hrun, v', w', rfl, hr', hro, hk⟩ | ⟨g, w', W', _, _, _, hk⟩
      · split at hk
        case h_2 => exact hk.elim
        rename_i r' s
        split at hk
        case isFalse => exact hk.elim
        rename_i hpure
        refine .inl ⟨n, _, W', hrun, ?_, pure_world hr' hpure⟩
        have : (E i J).int s = (E i J).int .tally := hk
        rw [htally, show (ys.take i).countP (E0.entries it · x) = ys.countP (E0.entries it · x) by rw [hi, List.take_length]] at this
        have h2 : BitVec.ofInt 32 ((E i J).int s) = BitVec.ofNat 32 (ys.countP (E0.entries it · x)) := by
          rw [this]; exact BitVec.ofInt_natCast ..
        exact congrArg (fun v => some (Value.num (.i32 v))) h2
      · exact hk.elim
    · have hi : i < ys.length := by have := hb.mp rfl; exact_mod_cast this
      simp only [ite_true] at h
      have hl : locItems p.image m.params (.arg 0) = some (b, k) := by simp only [locItems, hparams]; rfl
      obtain ⟨gx, okx, knx⟩ := itemValue_sound (E := E i J) hW (hloc i J) hl hget hi hitem
      have hargs : (E i J).args = [l.den (E i J), y.den (E i J)] := (facts0 i J).2.1.symm
      have hyx : y.den (E i J) = x := by
        have : args = [l.den (E i J), y.den (E i J)] := hargs
        simp only [args, List.cons.injEq, and_true] at this; exact this.2.symm
      obtain ⟨t', w3, hs3, hr3, h, ht'⟩ := sameVC_sound (E := E i J) rfl hW hr2
        (AllOk.cons (okx _) (AllOk.cons (((facts0 i J).2.2 _) y (by simp)) (by intro v hv; cases hv))) (h knx)
      obtain ⟨hit, w4, hs4, hp4, hhit, h⟩ := branch_sound hr3.path h
      have hsames := (hsame.trans hs3).trans hs4
      rcases runTo_sound (E := E i J) rfl hW (hR i J) L.head fuel (hr3.same hs4 hp4) (by rw [hsames.news]; exact hfr) h with ⟨_, _, _, _, _, _, _, _, _, hk⟩ | ⟨g, w', W', hreach, hr', hg, hk⟩
      · exact hk.elim
      · right
        have hentry : (hit = true ↔ E0.entries it (sx.den (E i J)) x = true) := by
          rw [hhit, ht', hyx]; exact Iff.rfl
        have hnext : (ys.take (i + 1)).countP (E0.entries it · x) = (ys.take i).countP (E0.entries it · x) + if hit = true then 1 else 0 := by
          rw [List.take_add_one, List.countP_append]
          congr 1
          rw [show ys[i]? = some (sx.den (E i J)) from gx]
          simp only [Option.toList, List.countP_cons, List.countP_nil, Nat.zero_add]
          simp only [← hentry]
        obtain ⟨_, rfl, _, hfacts', J', hden', hok'⟩ := arrive_sound (E := E i J) (j := i + 1)
          (by simp only [Env.int]; simp [E]) (by
            intro J' u hu
            cases hu
            rw [show ((E i J).at (i + 1) J') = E (i + 1) J' from rfl, htally, hnext]
            cases hit
            · simp only [Bool.false_eq_true, ite_false, htally]; omega
            · simp only [ite_true]
              have : (E i J).int (.add .tally (.lit 1)) = (E i J).int .tally + 1 := by simp only [Env.int]
              rw [this, htally]; omega) hr' hg hk
        refine ⟨_, _, _, ?_, ⟨i + 1, J', rfl, hden', hok', by omega, fun t ht => ?_, rfl⟩, hreach⟩
        · omega
        · exact (term_fixed (E i J) (i + 1) J' t (hfacts' t ht).1).2.mpr (hfacts' t ht).2
  have hr0 : Rep F ⟨[], [], [], [(isNull (.arg 0), false)], [], none⟩ W := initial_rep (by
    intro e he; simp only [List.mem_singleton] at he; subst he; simp only [Bool.false_eq_true, false_iff]; exact hknown) (by intro r h; cases h)
  rcases runTo_sound (E := F) rfl hW (hR 0 _) L.head fuel hr0 hfok h with ⟨_, _, _, _, _, _, _, _, _, hk⟩ | ⟨g, w', W', hreach, hr', hg, hk⟩
  · exact hk.elim
  · obtain ⟨_, rfl, _, hfacts', J', hden', hok'⟩ := arrive_sound (E := F) (j := 0) (by simp only [Env.int]; rfl) (by
      intro J' u hu; cases hu
      rw [show (F.at 0 J') = E 0 J' from rfl, htally]; simp only [Env.int, List.take_zero, List.countP_nil]; rfl) hr' hg hk
    rw [hfm.1] at hden' hok'
    refine .of_reaches hreach (hloop _ hfm.2 _ _ _ ⟨0, J', rfl, hden', hok', Nat.zero_le _, fun t ht => ?_, rfl⟩)
    exact (term_fixed F 0 J' t (hfacts' t ht).1).2.mpr (hfacts' t ht).2

/-- What is proven about the counting methods of a rule. -/
inductive AllCounted (it : Items) (p : Program) (fuel : Nat) : List Nat → Prop where
  | nil : AllCounted it p fuel []
  | cons {t : Nat} {ts : List Nat} (L : Loop) : (∀ E, (countEnter p fuel t L).holds E) → (∀ E, (countAround it p fuel t L).holds E) →
      AllCounted it p fuel ts → AllCounted it p fuel (t :: ts)

theorem AllCounted.sound {it : Items} {p : Program} {fuel : Nat} {ts : List Nat} (h : AllCounted it p fuel ts) : ∀ t ∈ ts, it.Counted p t := by
  induction h with
  | nil => intro t ht; cases ht
  | cons L h1 h2 _ ih =>
    intro t ht
    rcases List.mem_cons.mp ht with rfl | ht
    · exact count_sound fuel L h1 h2
    · exact ih t ht

/-- `loop_obligation` for the one comparison of a rule, with the proofs about its counting methods. -/
theorem loop_obligation' {c : Contract} {body : Image} {it : Items} (p : Program) (fuel : Nat) (counters : List Nat) (L : Loop)
    (hitems : c.items = [it]) (hload : load body = some p) (hvalid : p.valid = true)
    (htypes : (body.method body.entry).any (fun m => m.params == c.params && m.returns == c.returns) = true)
    (counted : AllCounted it p fuel counters)
    (enter : ∀ E, (enterLoop c p fuel counters L).holds E) (around : L.loops = true → ∀ E, (aroundLoop c p fuel counters L).holds E) : c.Obligation body :=
  loop_obligation p fuel counters L hload hvalid htypes (fun q hq t ht => by
    rw [hitems] at hq; rw [List.mem_singleton.mp hq]; exact counted.sound t ht) enter around

/-! ## What comparing the numbers means -/

/-- For an equivalence, two lists contain every entry equally often exactly if some order of the second one has the same entries as
    the first at every position. -/
theorem anyOrder_iff {α : Type} (same : α → α → Bool) (refl : ∀ x, same x x = true) (symm : ∀ x y, same x y = true → same y x = true)
    (trans : ∀ x y z, same x y = true → same y z = true → same x z = true) : ∀ (xs ys : List α), xs.length = ys.length →
    ((∀ x ∈ xs, xs.countP (same · x) = ys.countP (same · x)) ↔ ∃ zs, zs.Perm ys ∧ zs.length = xs.length ∧ ∀ e ∈ xs.zip zs, same e.1 e.2 = true) := by
  have pair (x y z : α) (h : same x y = true) : same x z = same y z := by
    cases h1 : same x z <;> cases h2 : same y z <;> try rfl
    · rw [trans x y z h h2] at h1; cases h1
    · rw [trans y x z (symm x y h) h1] at h2; cases h2
  have back : ∀ (xs zs : List α) (x : α), zs.length = xs.length → (∀ e ∈ xs.zip zs, same e.1 e.2 = true) →
      xs.countP (same · x) = zs.countP (same · x) := by
    intro xs
    induction xs with
    | nil => intro zs x hl _; cases zs with
      | nil => rfl
      | cons z zs => simp at hl
    | cons a xs ih => intro zs x hl h; cases zs with
      | nil => simp at hl
      | cons z zs =>
        have h1 := h (a, z) (by simp)
        have h2 := ih zs x (by simpa using hl) fun e he => h e (by simp [he])
        simp only [List.countP_cons, h2, pair a z x h1]
  intro xs
  induction xs with
  | nil => intro ys hl; cases ys with
    | nil => exact ⟨fun _ => ⟨[], .refl _, rfl, by simp⟩, fun _ => by simp⟩
    | cons y ys => simp at hl
  | cons a xs ih =>
    intro ys hl
    constructor
    · intro h
      have h0 := h a (List.mem_cons_self ..)
      have hpos : 0 < ys.countP (same · a) := by rw [← h0]; simp [refl]
      obtain ⟨y, hy, hya⟩ := List.countP_pos_iff.mp hpos
      obtain ⟨s, t, rfl⟩ := List.append_of_mem hy
      have hperm : (s ++ y :: t).Perm (y :: (s ++ t)) := List.perm_middle
      obtain ⟨zs, h1, h2, h3⟩ := (ih (s ++ t) (by simp only [List.length_cons, List.length_append] at hl ⊢; omega)).mp fun x hx => by
        have := h x (List.mem_cons_of_mem _ hx)
        rw [hperm.countP_eq] at this
        simp only [List.countP_cons, pair y a x hya] at this
        omega
      refine ⟨y :: zs, (h1.cons y).trans hperm.symm, by simp [h2], fun e he => ?_⟩
      rcases List.mem_cons.mp (by simpa using he) with rfl | he
      · exact symm y a hya
      · exact h3 e he
    · rintro ⟨zs, h1, h2, h3⟩ x _
      rw [back _ zs x h2 h3, h1.countP_eq]

end Selvage.Program
