import Selvage.Program.Values

/-!
# Soundness of the symbolic execution (ADR-05)

`conditions_sound`: if the conditions of a rule hold for every start, the program satisfies the rule. The relation
`Rep` says which heap a symbolic world stands for. Proven, not trusted.
-/

namespace Selvage.Program
open Selvage

variable {E : Env}

/-- What the stores made of the value `v` of this field. -/
noncomputable def applyWrites (E : Env) (a f : Nat) (v : Value) : List (Loc × Nat × SVal) → Value
  | [] => v
  | (l, f', u) :: rest => if f' = f ∧ E.loc l = some a then u.den E else applyWrites E a f v rest

def SObj.Rep (E : Env) (i : Image) : SObj → Obj → Prop
  | .inst c fields, o => ∃ values, o = .inst (some c.token) c.bases values ∧
      ∀ f fd, i.field f = some fd → values f = ((assoc fields f).getD (szero fd.kind)).den E
  | .delegate t m, o => o = .delegate (t.den E).address m
  | .comparer t m, o => o = .comparer (t.den E).address m

def SObj.Ok (E : Env) (n : Nat) : SObj → Prop
  | .inst _ fields => ∀ e ∈ fields, e.2.Ok E n
  | .delegate t _ | .comparer t _ => t.Ok E n ∧ ∀ l, t = .loc l → E.loc l ≠ none

structure Rep (E : Env) (w : SWorld) (W : World) : Prop where
  size : W.heap.length = E.world.heap.length + w.news.length
  old : ∀ (a : Nat) (exact : Option Nat) (types : List Nat) (values : Nat → Value),
    E.world.heap[a]? = some (Obj.inst exact types values) →
    ∃ values', W.heap[a]? = some (Obj.inst exact types values') ∧ ∀ f, values' f = applyWrites E a f (values f) w.writes
  delegates : ∀ (a : Nat) (t : Option Nat) (m : Nat), E.world.heap[a]? = some (Obj.delegate t m) → W.heap[a]? = some (Obj.delegate t m)
  arrays : ∀ (a : Nat) (b : Bool) (k : Kind) (vs : List Value), E.world.heap[a]? = some (Obj.items b k vs) → W.heap[a]? = some (Obj.items b k vs)
  iterators : ∀ (a : Nat) (xs : List Value), E.world.heap[a]? = some (Obj.reverseIterator xs) → W.heap[a]? = some (Obj.reverseIterator xs)
  comparers : ∀ (a : Nat) (t : Option Nat) (m : Nat), E.world.heap[a]? = some (Obj.comparer t m) → W.heap[a]? = some (Obj.comparer t m)
  news : ∀ (n : Nat) (o : SObj), w.news[n]? = some o → ∃ O, W.heap[E.world.heap.length + n]? = some O ∧ o.Rep E E.image O
  statics : ∀ t, W.statics t = match assoc w.statics t with | some v => v.den E | none => E.world.statics t
  newsOk : ∀ o ∈ w.news, o.Ok E w.news.length
  writesOk : ∀ e ∈ w.writes, e.2.2.Ok E w.news.length
  staticsOk : ∀ e ∈ w.statics, e.2.Ok E w.news.length
  path : PathOk E w.path
  rule : ∀ r, w.rule = some r → E.rule = some r

theorem assoc_mem {α : Type} {l : List (Nat × α)} {k : Nat} {v : α} (h : assoc l k = some v) : (k, v) ∈ l := by
  induction l with
  | nil => simp [assoc] at h
  | cons e rest ih =>
    obtain ⟨k', v'⟩ := e
    simp only [assoc] at h
    split at h
    · cases h; subst_vars; exact List.mem_cons_self ..
    · exact List.mem_cons_of_mem _ (ih h)

/-- The world is the same up to what is known about the path. -/
structure SWorld.Same (w w' : SWorld) : Prop where
  news : w'.news = w.news
  writes : w'.writes = w.writes
  statics : w'.statics = w.statics
  rule : w'.rule = w.rule

theorem SWorld.Same.refl (w : SWorld) : w.Same w := ⟨rfl, rfl, rfl, rfl⟩
theorem SWorld.Same.trans {a b c : SWorld} (h : a.Same b) (h' : b.Same c) : a.Same c :=
  ⟨h'.news.trans h.news, h'.writes.trans h.writes, h'.statics.trans h.statics, h'.rule.trans h.rule⟩

theorem Rep.again {w w' : SWorld} {W : World} (h : Rep E w W) (hn : w'.news = w.news) (hw : w'.writes = w.writes) (ht : w'.statics = w.statics)
    (hp : PathOk E w'.path) (hu : ∀ r, w'.rule = some r → E.rule = some r) : Rep E w' W where
  size := by rw [hn]; exact h.size
  old := by rw [hw]; exact h.old
  delegates := h.delegates
  arrays := h.arrays
  iterators := h.iterators
  comparers := h.comparers
  news := by rw [hn]; exact h.news
  statics := by rw [ht]; exact h.statics
  newsOk := by rw [hn]; exact h.newsOk
  writesOk := by rw [hn, hw]; exact h.writesOk
  staticsOk := by rw [hn, ht]; exact h.staticsOk
  path := hp
  rule := hu

theorem Rep.same {w w' : SWorld} {W : World} (h : Rep E w W) (hs : w.Same w') (hp : PathOk E w'.path) : Rep E w' W :=
  h.again hs.news hs.writes hs.statics hp (by rw [hs.rule]; exact h.rule)

theorem branch_sound {p : Term} {w : SWorld} {k : Bool → SWorld → VC} (hw : PathOk E w.path) (h : (branch p w k).holds E) :
    ∃ b w', w.Same w' ∧ PathOk E w'.path ∧ (b = true ↔ E.prop p) ∧ (k b w').holds E := by
  unfold branch at h
  split at h
  · exact ⟨true, w, .refl w, hw, by simp [Env.prop], h⟩
  · exact ⟨false, w, .refl w, hw, by simp [Env.prop], h⟩
  · rename_i q
    split at h
    · rename_i b hb
      have := lookup_sound hw hb
      exact ⟨!b, w, .refl w, hw, by simp only [Env.prop, ← this]; cases b <;> simp, h⟩
    · by_cases hq : E.prop q
      · exact ⟨false, { w with path := learn w.path q true }, ⟨rfl, rfl, rfl, rfl⟩, learn_sound hw (by simp [hq]), by simp [Env.prop, hq], h.1 hq⟩
      · exact ⟨true, { w with path := learn w.path q false }, ⟨rfl, rfl, rfl, rfl⟩, learn_sound hw (by simp [hq]), by simp [Env.prop, hq], h.2 hq⟩
  · split at h
    · rename_i b hb
      exact ⟨b, w, .refl w, hw, lookup_sound hw hb, h⟩
    · by_cases hq : E.prop p
      · exact ⟨true, { w with path := learn w.path p true }, ⟨rfl, rfl, rfl, rfl⟩, learn_sound hw (by simp [hq]), by simp [hq], h.1 hq⟩
      · exact ⟨false, { w with path := learn w.path p false }, ⟨rfl, rfl, rfl, rfl⟩, learn_sound hw (by simp [hq]), by simp [hq], h.2 hq⟩

/-! ## Reading -/

theorem field_mem {i : Image} {f : Nat} {fd : Field} (h : i.field f = some fd) : fd ∈ i.fields ∧ fd.token = f := by
  unfold Image.field at h
  exact ⟨List.mem_of_find?_eq_some h, by simpa using List.find?_some h⟩

theorem congruence_holds {reads : List (Loc × Nat)} {l : Loc} {f : Nat} {x : Loc → Term}
    (hx : ∀ l', E.loc l = E.loc l' → E.int (x l) = E.int (x l')) : E.prop (congruence reads l f x) := by
  induction reads with
  | nil => simp [congruence, Env.prop]
  | cons e rest ih =>
    obtain ⟨l', f'⟩ := e
    simp only [congruence]
    split
    · simp only [prop_mkAnd, prop_mkOr, prop_mkNot, Env.prop, Env.int, number_inj]
      refine ⟨?_, ih⟩
      by_cases h : E.loc l = E.loc l'
      · exact .inr (hx l' h)
      · exact .inl h
    · exact ih

theorem slot_eq {l : Loc} {a : Nat} {exact : Option Nat} {types : List Nat} {values : Nat → Value} (hl : E.loc l = some a)
    (ho : E.world.heap[a]? = some (.inst exact types values)) {f : Nat} {fd : Field} (hf : E.image.field f = some fd) :
    E.slot (E.loc l) f = values f := by
  simp [Env.slot, hl, ho, hf]

theorem ofClass_iff {l : Loc} {a cls : Nat} {exact : Option Nat} {types : List Nat} {values : Nat → Value} (hl : E.loc l = some a)
    (ho : E.world.heap[a]? = some (.inst exact types values)) (hf : (E.image.field cls).isNone = true) :
    E.prop (ofClass l cls) ↔ types.contains cls = true := by
  have hf' : (E.image.field cls).isSome = false := by cases h : E.image.field cls <;> simp_all
  simp only [ofClass, Env.prop, Env.int, Env.slot, hl, ho, hf', Bool.false_eq_true, ite_false]
  cases types.contains cls <;> simp [Value.int]

theorem readBase_sound (hE : E.world.Ok E.image) {l : Loc} {a f : Nat} {fd : Field} {exact : Option Nat} {types : List Nat}
    {values : Nat → Value} {w : SWorld} {k : SVal → SWorld → VC} (hf : E.image.field f = some fd) (hl : E.loc l = some a)
    (ho : E.world.heap[a]? = some (.inst exact types values)) (h : (readBase l fd w k).holds E) :
    ∃ v w', w.Same w' ∧ w'.path = w.path ∧ v.den E = values f ∧ (∀ n, v.Ok E n) ∧ (k v w').holds E := by
  obtain ⟨hm, ht⟩ := field_mem hf
  have hk := hE.fields a exact types values ho fd hm
  have hs := slot_eq hl ho hf
  rw [ht] at hk
  unfold readBase at h
  simp only [ht] at h
  generalize hw' : (if w.reads.contains (l, f) = true then w else { w with reads := (l, f) :: w.reads }) = w' at h
  have same : w.Same w' ∧ w'.path = w.path := by
    subst hw'; split
    · exact ⟨.refl w, rfl⟩
    · exact ⟨⟨rfl, rfl, rfl, rfl⟩, rfl⟩
  have cong1 : E.prop (congruence (priorReads w l f) l f (.field · f)) :=
    congruence_holds fun l' e => by simp only [Env.int, e]
  have cong2 : E.prop (congruence (priorReads w l f) l f (fun l => .addr (.field l f))) :=
    congruence_holds fun l' e => by simp only [Env.int, Env.loc, e]
  split at h
  · rename_i hkind; rw [hkind] at hk; simp only [HasKind] at hk
    have hr : E.int (.field l f) = 0 ∨ E.int (.field l f) = 1 := by
      simp only [Env.int, hs]; rcases hk with hk | hk <;> simp [hk, Value.int]
    refine ⟨_, w', same.1, same.2, ?_, ?_, h cong1 ?_⟩
    · simp only [SVal.den, Env.int, Env.prop, hs]
      rcases hk with hk | hk <;> rw [hk] <;> simp [Value.int]
    · intro n; simp only [SVal.Ok, Env.int]; split <;> simp [In32]
    · have e0 : E.int (.lit 0) = 0 := by simp [Env.int]
      have e1 : E.int (.lit 1) = 1 := by simp [Env.int]
      simp only [Env.prop, e0, e1]; omega
  · rename_i hkind; rw [hkind] at hk; obtain ⟨b, hb⟩ := hk
    have hr : E.int (.field l f) = b.toInt := by simp only [Env.int, hs, hb, Value.int]
    have hr' : In32 (E.int (.field l f)) := by rw [hr]; exact in32_toInt b
    exact ⟨.i32 (.field l f), w', same.1, same.2, by rw [den_i32 hr, hb], fun _ => hr', h cong1 (by simpa using hr')⟩
  · rename_i hkind; rw [hkind] at hk; obtain ⟨b, hb⟩ := hk
    have hr : E.int (.field l f) = b.toInt := by simp only [Env.int, hs, hb, Value.int]
    have hr' : In64 (E.int (.field l f)) := by rw [hr]; exact in64_toInt b
    exact ⟨.i64 (.field l f), w', same.1, same.2, by rw [den_i64 hr, hb], fun _ => hr', h cong1 (by simpa using hr')⟩
  · rename_i t hkind; rw [hkind] at hk; obtain ⟨b, hb, hw, hlo, hhi⟩ := hk
    have hr : E.int (.field l f) = signed b := by simp only [Env.int, hs, hb]; cases b <;> rfl
    have h := h cong1 (by rw [prop_between, hr]; exact ⟨hlo, hhi⟩)
    cases b with
    | i32 b =>
      have hw : t.wide = false := hw.symm
      simp only [hw, Bool.false_eq_true, ite_false] at h
      exact ⟨.i32 (.field l f), w', same.1, same.2, by rw [den_i32 hr, hb], fun _ => by simp only [SVal.Ok, hr]; exact in32_toInt b, h⟩
    | i64 b =>
      have hw : t.wide = true := hw.symm
      simp only [hw, ite_true] at h
      exact ⟨.i64 (.field l f), w', same.1, same.2, by rw [den_i64 hr, hb], fun _ => by simp only [SVal.Ok, hr]; exact in64_toInt b, h⟩
  · rename_i c hkind; rw [hkind] at hk; obtain ⟨r, hr, href⟩ := hk
    have hloc : E.loc (.field l f) = r := by simp only [Env.loc, hs, hr, Value.address]
    refine ⟨.loc (.field l f), w', same.1, same.2, by simp [SVal.den, hloc, hr], fun _ => ?_, h cong2 ?_⟩
    · obtain ⟨t', o', k'⟩ := fd
      cases hkind
      refine ⟨by simp only [locClass, hf, hloc]; exact href, ?_⟩
      simp only [locItems, hf]; intro b k h; cases h
    · simp only [Env.prop, Env.int]; cases E.loc (.field l f) <;> simp [number] <;> omega
  · rename_i b e hkind; rw [hkind] at hk; obtain ⟨r, hr, harr⟩ := hk
    have hloc : E.loc (.field l f) = r := by simp only [Env.loc, hs, hr, Value.address]
    refine ⟨.loc (.field l f), w', same.1, same.2, by simp [SVal.den, hloc, hr], fun _ => ?_, h cong2 ?_⟩
    · obtain ⟨t', o', k'⟩ := fd
      cases hkind
      refine ⟨?_, ?_⟩
      · simp only [locClass, hf, hloc]; intro a ha; obtain ⟨items, hi⟩ := harr a ha; exact ⟨_, hi, trivial⟩
      · simp only [locItems, hf, hloc, Option.some.injEq, Prod.mk.injEq]; rintro b k ⟨rfl, rfl⟩; exact harr
    · simp only [Env.prop, Env.int]; cases E.loc (.field l f) <;> simp [number] <;> omega
  · exact h.elim

theorem readOld_sound (hE : E.world.Ok E.image) {l : Loc} {a f n : Nat} {fd : Field} {exact : Option Nat} {types : List Nat}
    {values : Nat → Value} (hf : E.image.field f = some fd) (hl : E.loc l = some a)
    (ho : E.world.heap[a]? = some (.inst exact types values)) {writes : List (Loc × Nat × SVal)} (hwr : ∀ e ∈ writes, e.2.2.Ok E n)
    {w : SWorld} {k : SVal → SWorld → VC} (hp : PathOk E w.path) (h : (readOld l fd writes w k).holds E) :
    ∃ v w', w.Same w' ∧ PathOk E w'.path ∧ v.den E = applyWrites E a f (values f) writes ∧ v.Ok E n ∧ (k v w').holds E := by
  have ht := (field_mem hf).2
  induction writes generalizing w with
  | nil =>
    obtain ⟨v, w', h1, h2, h3, h4, h5⟩ := readBase_sound hE hf hl ho h
    exact ⟨v, w', h1, h2 ▸ hp, h3, h4 n, h5⟩
  | cons e rest ih =>
    obtain ⟨l', f', v⟩ := e
    have hrest : ∀ e ∈ rest, e.2.2.Ok E n := fun e he => hwr e (List.mem_cons_of_mem _ he)
    have hv : v.Ok E n := hwr _ (List.mem_cons_self ..)
    simp only [readOld, ht] at h
    simp only [applyWrites]
    split at h
    · split at h
      · subst_vars; exact ⟨v, w, .refl w, hp, by simp [hl], hv, h⟩
      · obtain ⟨b, w1, hs, hp1, hb, h⟩ := branch_sound hp h
        simp only [Env.prop, Env.int, number_inj, hl] at hb
        cases b
        · obtain ⟨u, w2, h1, h2, h3, h4, h5⟩ := ih hrest hp1 h
          exact ⟨u, w2, hs.trans h1, h2, by rw [h3, ite_eq_right (by simp at hb; simp [hb])], h4, h5⟩
        · exact ⟨v, w1, hs, hp1, by rw [ite_eq_left ⟨by assumption, hb.mp rfl⟩], hv, h⟩
    · obtain ⟨u, w2, h1, h2, h3, h4, h5⟩ := ih hrest hp h
      exact ⟨u, w2, h1, h2, by rw [h3, ite_eq_right (by simp [*])], h4, h5⟩

/-- An object whose class the reference names has the fields of that class. -/
theorem known_inst {l : Loc} {a : Nat} {c : Class} (hk : E.Knows l) (hl : E.loc l = some a)
    (hc : (locClass E.image E.params l).bind E.image.cls = some c) :
    ∃ exact types values, E.world.heap[a]? = some (.inst exact types values) ∧ (∀ b ∈ c.bases, b ∈ types) ∧
      (c.isSealed = true → exact = some c.token) := by
  obtain ⟨o, ho, hco⟩ := hk.1 a hl
  simp only [Conforms, hc] at hco
  obtain ⟨exact, types, values, rfl, h1, h2⟩ := hco
  exact ⟨exact, types, values, ho, h1, h2⟩

theorem hasFieldsOf_sound {w : SWorld} {l : Loc} {a owner : Nat} {c : Class} {exact : Option Nat} {types : List Nat} {values : Nat → Value}
    (hp : PathOk E w.path) (hl : E.loc l = some a) (ho : E.world.heap[a]? = some (.inst exact types values))
    (hsub : ∀ b ∈ c.bases, b ∈ types) (h : hasFieldsOf E.image w l c owner = true) : types.contains owner = true := by
  simp only [hasFieldsOf, Bool.or_eq_true, Bool.and_eq_true, beq_iff_eq] at h
  rcases h with h | ⟨h1, h2⟩
  · simp only [List.contains_iff_mem] at h ⊢; exact hsub _ h
  · exact (ofClass_iff hl ho h1).mp ((lookup_sound hp h2).mp rfl)

/-- What `isinstVC` goes on with is what `isinst` leaves on the stack. -/
theorem isinstVC_sound {v : SVal} {cls : Nat} {w : SWorld} {W : World} {k : SVal → SWorld → VC} (hr : Rep E w W)
    (hv : v.Ok E w.news.length) (h : (isinstVC E.image E.params v cls w k).holds E) :
    ∃ u w', w.Same w' ∧ Rep E w' W ∧ u.Ok E w.news.length ∧ (u = .null ∨ u = v) ∧ (k u w').holds E ∧
      ((v.den E = .ref none ∧ u.den E = .ref none) ∨ ∃ a exact types values, v.den E = .ref (some a) ∧
        W.heap[a]? = some (.inst exact types values) ∧ u.den E = .ref (if types.contains cls then some a else none)) := by
  unfold isinstVC at h
  split at h
  · exact ⟨.null, w, .refl w, hr, trivial, .inl rfl, h, .inl ⟨rfl, rfl⟩⟩
  · rename_i n
    split at h
    · rename_i c fields hn
      obtain ⟨O, hO, values, rfl, _⟩ := hr.news n _ hn
      refine ⟨_, w, .refl w, hr, ?_, ?_, h, .inr ⟨_, _, _, _, rfl, hO, ?_⟩⟩
      · split
        · exact hv
        · trivial
      · split
        · exact .inr rfl
        · exact .inl rfl
      · split <;> simp [SVal.den, *]
    · exact h.elim
  · rename_i l
    split at h
    · rename_i c hcls
      split at h
      · rename_i hin
        refine ⟨_, w, .refl w, hr, hv, .inr rfl, h, ?_⟩
        cases hx : E.loc l with
        | none => exact .inl ⟨by simp [SVal.den, hx], by simp [SVal.den, hx]⟩
        | some a =>
          obtain ⟨exact, types, values, ho, hsub, _⟩ := known_inst hv hx hcls
          obtain ⟨values', ho', _⟩ := hr.old a _ _ _ ho
          have : types.contains cls = true := by simp only [List.contains_iff_mem] at hin ⊢; exact hsub _ hin
          exact .inr ⟨a, exact, types, values', by simp [SVal.den, hx], ho', by simp only [SVal.den, hx, this, ite_true]⟩
      · split at h
        · rename_i hf
          obtain ⟨b, w1, hs, hp1, hb, h⟩ := branch_sound hr.path h
          rw [isNull_iff] at hb
          cases b
          · obtain ⟨a, hx⟩ : ∃ a, E.loc l = some a := by
              cases hx : E.loc l with
              | none => simp [hx] at hb
              | some a => exact ⟨a, rfl⟩
            obtain ⟨exact, types, values, ho, _, _⟩ := known_inst hv hx hcls
            obtain ⟨values', ho', _⟩ := hr.old a _ _ _ ho
            simp only [Bool.false_eq_true, ite_false] at h
            obtain ⟨b, w2, hs2, hp2, hb2, h⟩ := branch_sound hp1 h
            rw [ofClass_iff hx ho hf] at hb2
            refine ⟨_, w2, hs.trans hs2, (hr.same hs hp1).same hs2 hp2, ?_, ?_, h, .inr ⟨a, exact, types, values', by simp [SVal.den, hx], ho', ?_⟩⟩
            · cases b
              · trivial
              · exact hv
            · cases b
              · exact .inl rfl
              · exact .inr rfl
            · cases b
              · have : types.contains cls = false := by cases ht : types.contains cls <;> simp_all
                simp only [Bool.false_eq_true, ite_false, SVal.den, this]
              · simp only [ite_true, SVal.den, hx, hb2.mp rfl]
          · exact ⟨.null, w1, hs, hr.same hs hp1, trivial, .inl rfl, h, .inl ⟨by simp [SVal.den, hb.mp rfl], rfl⟩⟩
        · exact h.elim
    · exact h.elim
  · exact h.elim

/-- What `castVC` goes on with is what `castclass` leaves on the stack, and the cast does not fail. -/
theorem castVC_sound {v : SVal} {cls : Nat} {w : SWorld} {W : World} {k : SVal → SWorld → VC} (hr : Rep E w W)
    (hv : v.Ok E w.news.length) (h : (castVC E.image E.params v cls w k).holds E) :
    ∃ u w', w.Same w' ∧ Rep E w' W ∧ u.Ok E w.news.length ∧ (k u w').holds E ∧
      ((v.den E = .ref none ∧ u.den E = .ref none) ∨ ∃ a exact types values, v.den E = .ref (some a) ∧
        W.heap[a]? = some (.inst exact types values) ∧ types.contains cls = true ∧ u.den E = .ref (some a)) := by
  obtain ⟨u, w', h1, h2, hu, hu', h, h3⟩ := isinstVC_sound hr hv h
  have found (hk : (k u w').holds E) (hn : u.den E = .ref none → v.den E = .ref none) :
      ∃ u w', w.Same w' ∧ Rep E w' W ∧ u.Ok E w.news.length ∧ (k u w').holds E ∧
        ((v.den E = .ref none ∧ u.den E = .ref none) ∨ ∃ a exact types values, v.den E = .ref (some a) ∧
          W.heap[a]? = some (.inst exact types values) ∧ types.contains cls = true ∧ u.den E = .ref (some a)) := by
    refine ⟨u, w', h1, h2, hu, hk, ?_⟩
    rcases h3 with h3 | ⟨a, exact, types, values, e1, e2, e3⟩
    · exact .inl h3
    · cases ht : types.contains cls with
      | true => exact .inr ⟨a, exact, types, values, e1, e2, ht, by rw [ht] at e3; simpa using e3⟩
      | false => rw [ht] at e3; rw [hn (by simpa using e3)] at e1; cases e1
  split at h
  · exact found h fun _ => rfl
  · obtain ⟨hl, h⟩ := need_sound h
    exact found h fun _ => by simp [SVal.den, (isNull_iff _).mp hl]
  · exact h.elim
  · have found := found h
    rcases hu' with rfl | rfl
    · cases v <;> simp_all
    · exact found id

/-- What `loadVC` finds is what a load from that heap finds. -/
theorem loadVC_sound (hE : E.world.Ok E.image) {v : SVal} {f : Nat} {old : Bool} {w : SWorld} {W : World}
    {k : Option SVal → SWorld → VC} (hr : Rep E w W) (hv : v.Ok E w.news.length)
    (h : (loadVC E.image E.params v f old w k).holds E) :
    ∃ r w', w.Same w' ∧ Rep E w' W ∧ (k r w').holds E ∧
      match r with
      | none => v.den E = .ref none
      | some u => u.Ok E w.news.length ∧ ∃ a, v.den E = .ref (some a) ∧
          E.image.load (if old then E.world.heap else W.heap) a f = some (u.den E) := by
  unfold loadVC at h
  split at h
  · exact h.elim
  rename_i fd hf
  split at h
  · exact ⟨none, w, .refl w, hr, h, rfl⟩
  · rename_i n
    split at h
    · exact h.elim
    rename_i hold
    split at h
    · rename_i c fields hn
      split at h
      · rename_i hc
        obtain ⟨O, hO, values, rfl, hval⟩ := hr.news n _ hn
        refine ⟨_, w, .refl w, hr, h, ?_, _, rfl, ?_⟩
        · cases ha : assoc fields f with
          | none => exact ok_szero _ _
          | some u => exact hr.newsOk _ (List.mem_of_getElem? hn) _ (assoc_mem ha)
        · simp only [Bool.not_eq_true] at hold
          simp only [Image.load, hf, hold, Bool.false_eq_true, ite_false, hO, ite_eq_left hc, hval f fd hf]
      · exact h.elim
    · exact h.elim
  · rename_i l
    split at h
    · rename_i c hcls
      split at h
      · rename_i hown
        obtain ⟨b, w1, hs, hp1, hb, h⟩ := branch_sound hr.path h
        rw [isNull_iff] at hb
        have hr1 := hr.same hs hp1
        cases b
        · obtain ⟨a, ha⟩ : ∃ a, E.loc l = some a := by
            cases hx : E.loc l with
            | none => simp [hx] at hb
            | some a => exact ⟨a, rfl⟩
          obtain ⟨exact, types, values, ho, hsub, _⟩ := known_inst hv ha hcls
          have hin : types.contains fd.owner = true := hasFieldsOf_sound hr.path ha ho hsub hown
          simp only [Bool.false_eq_true, ite_false] at h
          have hwr : ∀ e ∈ (if old = true then [] else w1.writes), e.2.2.Ok E w1.news.length := by
            split
            · simp
            · exact hr1.writesOk
          obtain ⟨u, w2, hs2, hp2, hden, hu, h⟩ := readOld_sound hE hf ha ho hwr hp1 h
          refine ⟨some u, w2, hs.trans hs2, hr1.same hs2 hp2, h, hs.news ▸ hu, a, by simp [SVal.den, ha], ?_⟩
          cases old
          · obtain ⟨values', ho', hv'⟩ := hr1.old a _ _ _ ho
            simp only [Image.load, hf, Bool.false_eq_true, ite_false, ho', ite_eq_left hin, hden, hv' f]
          · simp only [Image.load, hf, ite_true, ho, ite_eq_left hin, hden, applyWrites]
        · exact ⟨none, w1, hs, hr1, h, by simp [SVal.den, hb.mp rfl]⟩
      · exact h.elim
    · exact h.elim
  · exact h.elim

/-! ## Writing -/

theorem modify_get (heap : List Obj) (a b : Nat) (g : Obj → Obj) :
    (heap.modify a g)[b]? = if a = b then heap[b]?.map g else heap[b]? := by
  rw [List.getElem?_modify]; split <;> cases heap[b]? <;> simp [*]

theorem SObj.Ok.mono {n m : Nat} {o : SObj} (h : o.Ok E n) (hm : n ≤ m) : o.Ok E m := by
  cases o with
  | inst c fs => exact fun e he => (h e he).mono hm
  | delegate t m' | comparer t m' => exact ⟨SVal.Ok.mono h.1 hm, h.2⟩

theorem storeVC_sound {o v : SVal} {f : Nat} {w : SWorld} {W : World} {k : SWorld → VC} (hr : Rep E w W)
    (ho : o.Ok E w.news.length) (hv : v.Ok E w.news.length) (h : (storeVC E.image E.params o f v w k).holds E) :
    ∃ a heap w', o.den E = .ref (some a) ∧ E.image.store W.heap a f (v.den E) = some heap ∧
      Rep E w' { W with heap := heap } ∧ w'.news.length = w.news.length ∧ (k w').holds E := by
  unfold storeVC at h
  split at h
  · exact h.elim
  rename_i fd hf
  split at h
  · exact h.elim
  rename_i ok hok
  replace h := need_sound h
  obtain ⟨hp, h⟩ := h
  have hacc := accept_sound hok hp
  split at h
  · rename_i n
    split at h
    · rename_i c fields hn
      split at h
      · rename_i hc
        obtain ⟨O, hO, values, rfl, hval⟩ := hr.news n _ hn
        have hlt : n < w.news.length := (List.getElem?_eq_some_iff.mp hn).1
        have hload : E.image.load W.heap (E.world.heap.length + n) f = some (values f) := by
          simp only [Image.load, hf, hO, ite_eq_left hc]
        refine ⟨_, _, _, rfl, by simp only [Image.store, hf, hload, ite_eq_left hacc]; rfl, ?_, by simp, h⟩
        exact {
          size := by simp [hr.size]
          old := fun a exact types vs ha => by
            have : a < E.world.heap.length := (List.getElem?_eq_some_iff.mp ha).1
            obtain ⟨vs', h1, h2⟩ := hr.old a _ _ _ ha
            exact ⟨vs', by rw [modify_get, ite_eq_right (by omega)]; exact h1, h2⟩
          delegates := fun a t m ha => by
            have : a < E.world.heap.length := (List.getElem?_eq_some_iff.mp ha).1
            rw [modify_get, ite_eq_right (by omega)]; exact hr.delegates a t m ha
          arrays := fun a b t m ha => by
            have : a < E.world.heap.length := (List.getElem?_eq_some_iff.mp ha).1
            rw [modify_get, ite_eq_right (by omega)]; exact hr.arrays a b t m ha
          iterators := fun a xs ha => by
            have : a < E.world.heap.length := (List.getElem?_eq_some_iff.mp ha).1
            rw [modify_get, ite_eq_right (by omega)]; exact hr.iterators a xs ha
          comparers := fun a t m ha => by
            have : a < E.world.heap.length := (List.getElem?_eq_some_iff.mp ha).1
            rw [modify_get, ite_eq_right (by omega)]; exact hr.comparers a t m ha
          news := fun n' o' hn' => by
            simp only [modify_get, Nat.add_left_cancel_iff]
            simp only [List.getElem?_set] at hn'
            by_cases e : n = n'
            · subst e
              simp only [ite_true, hlt, Option.some.injEq] at hn'; subst hn'
              refine ⟨_, by simp only [ite_true, hO, Option.map_some]; rfl, _, rfl, fun f' fd' hf' => ?_⟩
              simp only [assoc]
              by_cases e : f' = f
              · subst e; simp
              · have e' : ¬ f = f' := fun h => e h.symm
                simp only [e, e', ite_false]; exact hval f' fd' hf'
            · simp only [e, ite_false] at hn' ⊢
              exact hr.news n' o' hn'
          statics := hr.statics
          newsOk := fun o' ho' => by
            simp only [List.length_set]
            rcases List.mem_or_eq_of_mem_set ho' with ho' | rfl
            · exact hr.newsOk o' ho'
            · intro e he
              rcases List.mem_cons.mp he with rfl | he
              · exact hv
              · exact hr.newsOk _ (List.mem_of_getElem? hn) e he
          writesOk := by simp only [List.length_set]; exact hr.writesOk
          staticsOk := by simp only [List.length_set]; exact hr.staticsOk
          path := hr.path
          rule := hr.rule }
      · exact h.elim
    · exact h.elim
  · rename_i l
    split at h
    · rename_i c hcls
      split at h
      · rename_i hown
        obtain ⟨b, w1, hs, hp1, hb, h⟩ := branch_sound hr.path h
        rw [isNull_iff] at hb
        have hr1 := hr.same hs hp1
        cases b
        · obtain ⟨a, ha⟩ : ∃ a, E.loc l = some a := by
            cases hx : E.loc l with
            | none => simp [hx] at hb
            | some a => exact ⟨a, rfl⟩
          obtain ⟨exact, types, values, hO, hsub, _⟩ := known_inst ho ha hcls
          have hin : types.contains fd.owner = true := hasFieldsOf_sound hr.path ha hO hsub hown
          simp only [Bool.false_eq_true, ite_false] at h
          obtain ⟨values', ho', hv'⟩ := hr1.old a _ _ _ hO
          have hload : E.image.load W.heap a f = some (values' f) := by
            simp only [Image.load, hf, ho', ite_eq_left hin]
          have hlt : a < E.world.heap.length := (List.getElem?_eq_some_iff.mp hO).1
          refine ⟨a, _, _, by simp [SVal.den, ha], by simp only [Image.store, hf, hload, ite_eq_left hacc]; rfl, ?_,
            by simp [hs.news], h⟩
          exact {
            size := by simp [hr1.size]
            old := fun b exact types vs hb => by
              obtain ⟨vs', h1, h2⟩ := hr1.old b _ _ _ hb
              rw [modify_get]
              by_cases e : a = b
              · subst e
                refine ⟨_, by simp only [ite_true, h1, Option.map_some]; rfl, fun f' => ?_⟩
                simp only [applyWrites, ha, and_true]
                by_cases e : f' = f
                · subst e; simp
                · have e' : ¬ f = f' := fun h => e h.symm
                  simp only [e, e', ite_false]; exact h2 f'
              · refine ⟨vs', by simp only [e, ite_false]; exact h1, fun f' => ?_⟩
                simp only [applyWrites, ha, Option.some.injEq, e, and_false, ite_false]; exact h2 f'
            delegates := fun b t m hb => by
              rw [modify_get]
              by_cases e : a = b
              · subst e; rw [hO] at hb; cases hb
              · simp only [e, ite_false]; exact hr1.delegates b t m hb
            arrays := fun b l t m hb => by
              rw [modify_get]
              by_cases e : a = b
              · subst e; rw [hO] at hb; cases hb
              · simp only [e, ite_false]; exact hr1.arrays b l t m hb
            iterators := fun b xs hb => by
              rw [modify_get]
              by_cases e : a = b
              · subst e; rw [hO] at hb; cases hb
              · simp only [e, ite_false]; exact hr1.iterators b xs hb
            comparers := fun b t m hb => by
              rw [modify_get]
              by_cases e : a = b
              · subst e; rw [hO] at hb; cases hb
              · simp only [e, ite_false]; exact hr1.comparers b t m hb
            news := fun n o hn => by
              rw [modify_get, ite_eq_right (by omega)]; exact hr1.news n o hn
            statics := hr1.statics
            newsOk := hr1.newsOk
            writesOk := fun e he => by
              rcases List.mem_cons.mp he with rfl | he
              · exact hs.news ▸ hv
              · exact hr1.writesOk e he
            staticsOk := hr1.staticsOk
            path := hr1.path
            rule := hr1.rule }
        · exact h.elim
      · exact h.elim
    · exact h.elim
  · exact h.elim

/-- One more object. -/
theorem Rep.new {w : SWorld} {W : World} (hr : Rep E w W) {o : SObj} {O : Obj} (ho : o.Rep E E.image O)
    (hok : o.Ok E w.news.length) : Rep E { w with news := w.news ++ [o] } { W with heap := W.heap ++ [O] } where
  size := by simp [hr.size, Nat.add_assoc]
  old := fun a exact types vs ha => by
    have hlt : a < E.world.heap.length := (List.getElem?_eq_some_iff.mp ha).1
    obtain ⟨vs', h1, h2⟩ := hr.old a _ _ _ ha
    exact ⟨vs', by rw [List.getElem?_append_left (by rw [hr.size]; omega)]; exact h1, h2⟩
  delegates := fun a t m ha => by
    have hlt : a < E.world.heap.length := (List.getElem?_eq_some_iff.mp ha).1
    rw [List.getElem?_append_left (by rw [hr.size]; omega)]; exact hr.delegates a t m ha
  arrays := fun a b t m ha => by
    have hlt : a < E.world.heap.length := (List.getElem?_eq_some_iff.mp ha).1
    rw [List.getElem?_append_left (by rw [hr.size]; omega)]; exact hr.arrays a b t m ha
  iterators := fun a xs ha => by
    have hlt : a < E.world.heap.length := (List.getElem?_eq_some_iff.mp ha).1
    rw [List.getElem?_append_left (by rw [hr.size]; omega)]; exact hr.iterators a xs ha
  comparers := fun a t m ha => by
    have hlt : a < E.world.heap.length := (List.getElem?_eq_some_iff.mp ha).1
    rw [List.getElem?_append_left (by rw [hr.size]; omega)]; exact hr.comparers a t m ha
  news := fun n o' hn => by
    by_cases e : n < w.news.length
    · rw [List.getElem?_append_left e] at hn
      rw [List.getElem?_append_left (by rw [hr.size]; omega)]; exact hr.news n o' hn
    · have hn' := (List.getElem?_eq_some_iff.mp hn).1
      simp only [List.length_append, List.length_cons, List.length_nil] at hn'
      have : n = w.news.length := by omega
      subst this
      simp only [List.getElem?_concat_length, Option.some.injEq] at hn; subst hn
      exact ⟨O, by rw [← hr.size]; simp, ho⟩
  statics := hr.statics
  newsOk := fun o' ho' => by
    simp only [List.length_append, List.length_cons, List.length_nil]
    rcases List.mem_append.mp ho' with h | h
    · exact (hr.newsOk o' h).mono (by omega)
    · rw [List.mem_singleton.mp h]; exact hok.mono (by omega)
  writesOk := fun e he => (hr.writesOk e he).mono (by simp)
  staticsOk := fun e he => (hr.staticsOk e he).mono (by simp)
  path := hr.path
  rule := hr.rule

end Selvage.Program
